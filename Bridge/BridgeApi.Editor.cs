// BridgeApi (partial) — the multi-clip editor: project ops / undo through EditorProjectStore (shared with the control
// API), exports through EditorJobs, media pickers + probes, text pictures, the control-API switch, and the replies
// the window sends back to API requests. Pushes: window.onEditorOps, onEditorJobs, onEditorRemote, onEditorProbe,
// onEditorMediaPicked, onEditorPreviewRendered.
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    public partial class BridgeApi
    {
        private bool _editorWired;
        /// <summary>Hook this window into the store / job / API pushes (called by the editor page at start-up).</summary>
        public string EditorAttach()
        {
            if (!_editorWired)
            {
                _editorWired = true;
                EditorProjectStore.Sink = json => PostToWeb("window.onEditorOps && window.onEditorOps(" + json + ")");
                EditorJobs.Sink = json => PostToWeb("window.onEditorJobs && window.onEditorJobs(" + json + ")");
                EditorJobs.PillSink = o => { try { PostToWeb("window.onCapture && window.onCapture(\"exportjob\"," + JsonConvert.SerializeObject(o) + ")"); } catch { } };
                EditorUiLink.Post = PostToWeb;
                EditorCaptionsGen.ProgressSink = (id, phase, p) => PostToWeb("window.onEditorCaptionsProgress && window.onEditorCaptionsProgress(" + JsonConvert.SerializeObject(id) + "," + JsonConvert.SerializeObject(phase) + "," + Math.Round(p, 3).ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
                EditorCaptionsGen.DoneSink = r =>
                {
                    if ((bool?)r["ok"] == true)
                        PostToWeb("window.onEditorCaptions && window.onEditorCaptions(" + JsonConvert.SerializeObject((string?)r["track"] ?? "") + "," + (r["cues"] ?? new JArray()).ToString(Formatting.None) + "," + (r["style"] ?? JValue.CreateNull()).ToString(Formatting.None) + "," + r.ToString(Formatting.None) + ")");
                    else
                        PostToWeb("window.onEditorCaptionsFailed && window.onEditorCaptionsFailed(" + JsonConvert.SerializeObject((string?)r["item"] ?? "") + "," + JsonConvert.SerializeObject((string?)r["error"] ?? "") + ")");
                };
                EditorJobs.Start();
                try { _form.FormClosed += (s, e) => EditorDetach(); } catch { }
            }
            return EditorProjectStore.StateJson();
        }
        private void EditorDetach()
        {
            EditorProjectStore.Sink = null; EditorJobs.Sink = null; EditorJobs.PillSink = null; EditorUiLink.Post = null;
            EditorCaptionsGen.ProgressSink = null; EditorCaptionsGen.DoneSink = null;
            try { EditorProjectStore.Flush(); } catch { }
        }

        public string EditorState() => EditorProjectStore.StateJson();

        /// <summary>Apply a batch of ops (one undo step). merge = an undo-coalescing key for slider drags / typing.</summary>
        public string EditorApply(string opsJson, string label, string merge)
        {
            try
            {
                var tok = JToken.Parse(opsJson ?? "[]");
                var ops = tok as JArray ?? new JArray(tok);
                var r = EditorProjectStore.Apply(ops, "ui", string.IsNullOrEmpty(label) ? null : label, string.IsNullOrEmpty(merge) ? null : merge);
                return r.ToJson().ToString(Formatting.None);
            }
            catch (Exception ex) { return new JObject { ["ok"] = false, ["error"] = ex.Message }.ToString(Formatting.None); }
        }
        /// <summary>Like EditorApply, but first fills in media facts for add_item ops that name a library clip / a file
        /// (probe off the UI thread) → window.onEditorApplied(reqId, result).</summary>
        public void EditorApplyMedia(string opsJson, string label, string reqId)
        {
            Task.Run(async () =>
            {
                string res;
                try
                {
                    var tok = JToken.Parse(opsJson ?? "[]");
                    var ops = tok as JArray ?? new JArray(tok);
                    await EditorMedia.FillOpsAsync(ops);
                    foreach (var op in ops.OfType<JObject>())
                        if (op["item"]?["src"] is JToken s && s.Type == JTokenType.String) MainForm.EditorAllowSet[(string)s!] = 0;
                    res = EditorProjectStore.Apply(ops, "ui", string.IsNullOrEmpty(label) ? null : label).ToJson().ToString(Formatting.None);
                }
                catch (Exception ex) { res = new JObject { ["ok"] = false, ["error"] = ex.Message }.ToString(Formatting.None); }
                try { PostToWeb("window.onEditorApplied && window.onEditorApplied(" + JsonConvert.SerializeObject(reqId ?? "") + "," + res + ")"); } catch { }
            });
        }
        public string EditorUndo() =>EditorProjectStore.Undo("ui").ToJson().ToString(Formatting.None);
        public string EditorRedo() => EditorProjectStore.Redo("ui").ToJson().ToString(Formatting.None);
        public void EditorSetUi(string json) { try { EditorProjectStore.SetUiState(JObject.Parse(json)); } catch { } }

        public string EditorNewProject(string preset, string name) { EditorProjectStore.NewProject(preset, name, "ui"); return EditorProjectStore.StateJson(); }
        public bool EditorOpenProject(string id) => EditorProjectStore.Open(id, "ui");
        public bool EditorDeleteProject(string id) => EditorProjectStore.Delete(id);
        public string EditorListProjects() { try { return EditorProjectStore.List().ToString(Formatting.None); } catch { return "[]"; } }

        /// <summary>Media facts for files (paths JSON array) → window.onEditorProbe(path, info|null) per file.</summary>
        public void EditorProbe(string pathsJson)
        {
            Task.Run(async () =>
            {
                JArray paths; try { paths = JArray.Parse(pathsJson ?? "[]"); } catch { return; }
                foreach (var p in paths)
                {
                    string path = (string?)p ?? "";
                    string info = "null";
                    try { info = (await EditorMedia.ProbeAsync(path)).ToString(Formatting.None); } catch (Exception ex) { DiagLog.Line("EDITOR", "probe failed: " + ex.Message); }
                    PostToWeb("window.onEditorProbe && window.onEditorProbe(" + JsonConvert.SerializeObject(path) + "," + info + ")");
                }
            });
        }

        /// <summary>Black bars of an item's source (the crop pop-up's "Remove black bars") → window.onEditorBars(reqId, result).</summary>
        public void EditorDetectBars(string itemId, string reqId)
        {
            Task.Run(async () =>
            {
                string res;
                try
                {
                    var (path, t0, t1) = EditorControlTools.BarsSource(new JObject { ["id"] = itemId });
                    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                    res = (await EditorBars.DetectAsync(path, t0, t1, cts.Token)).ToString(Formatting.None);
                }
                catch (Exception ex) { res = new JObject { ["found"] = false, ["error"] = ex.Message }.ToString(Formatting.None); }
                try { PostToWeb("window.onEditorBars && window.onEditorBars(" + JsonConvert.SerializeObject(reqId ?? "") + "," + res + ")"); } catch { }
            });
        }

        /// <summary>"Add photo" / "Add music" / "Add video" file picker → window.onEditorMediaPicked(kind, [paths]).</summary>
        public void EditorPickMedia(string kind)
        {
            void Answer(string[] paths) { foreach (var p in paths) MainForm.EditorAllowSet[p] = 0; try { PostToWeb("window.onEditorMediaPicked && window.onEditorMediaPicked(" + JsonConvert.SerializeObject(kind) + "," + JsonConvert.SerializeObject(paths) + ")"); } catch { } }
            try
            {
                _form.BeginInvoke(new Action(() =>
                {
                    string[] result = Array.Empty<string>();
                    try
                    {
                        using var dlg = new OpenFileDialog
                        {
                            Title = kind == "audio" ? "Add music" : kind == "image" ? "Add photos" : "Add videos",
                            Filter = kind == "audio" ? "Audio|*.mp3;*.wav;*.m4a;*.aac;*.flac;*.ogg;*.opus|All files|*.*"
                                   : kind == "image" ? "Images|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.bmp|All files|*.*"
                                   : "Videos|*.mp4;*.mov;*.mkv;*.webm|All files|*.*",
                            Multiselect = true, CheckFileExists = true,
                        };
                        string start = Environment.GetFolderPath(kind == "audio" ? Environment.SpecialFolder.MyMusic : kind == "image" ? Environment.SpecialFolder.MyPictures : Environment.SpecialFolder.MyVideos);
                        try { if (System.IO.Directory.Exists(start)) dlg.InitialDirectory = start; } catch { }
                        if (dlg.ShowDialog(_form) == DialogResult.OK) result = dlg.FileNames ?? Array.Empty<string>();
                    }
                    catch { }
                    Answer(result);
                }));
            }
            catch { Answer(Array.Empty<string>()); }
        }

        private static readonly string[] PictureExt = { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp" };

        /// <summary>Ctrl+V / "Paste image": the picture on the clipboard → {paths: [...]} ({paths: []} when there is none).
        /// Picture files copied in Explorer are used where they are; picture data (a screenshot, "Copy image" in a
        /// browser) is saved as a PNG into the project's media folder (projects\&lt;id&gt;.assets).</summary>
        public string EditorPasteImage()
        {
            string Read()
            {
                var paths = new JArray();
                try
                {
                    if (Clipboard.ContainsFileDropList())
                    {
                        foreach (string? f in Clipboard.GetFileDropList())
                            if (!string.IsNullOrEmpty(f) && System.IO.File.Exists(f) && PictureExt.Contains(System.IO.Path.GetExtension(f).ToLowerInvariant()))
                            { MainForm.EditorAllowSet[f] = 0; paths.Add(f); }
                        if (paths.Count > 0) return new JObject { ["paths"] = paths }.ToString(Formatting.None);
                    }
                    byte[]? png = null;
                    // a browser / snipping tool also puts the PNG itself there (it keeps the transparency, a bitmap does not)
                    foreach (var fmt in new[] { "PNG", "image/png" })
                    {
                        if (png != null) break;
                        try { if (Clipboard.GetData(fmt) is System.IO.MemoryStream ms && ms.Length > 8) png = ms.ToArray(); } catch { }
                    }
                    if (png == null && Clipboard.ContainsImage())
                    {
                        using var img = Clipboard.GetImage();
                        if (img != null) { using var o = new System.IO.MemoryStream(); img.Save(o, System.Drawing.Imaging.ImageFormat.Png); png = o.ToArray(); }
                    }
                    if (png != null) paths.Add(SavePicture(png, ".png", "pasted"));
                }
                catch (Exception ex) { return new JObject { ["paths"] = paths, ["error"] = ex.Message }.ToString(Formatting.None); }
                return new JObject { ["paths"] = paths }.ToString(Formatting.None);
            }
            try { return _form.InvokeRequired ? (string)_form.Invoke(new Func<string>(Read)) : Read(); }
            catch (Exception ex) { return new JObject { ["paths"] = new JArray(), ["error"] = ex.Message }.ToString(Formatting.None); }
        }

        /// <summary>A picture dropped from a browser / Explorer (the window only gets its bytes): saved into the project's
        /// media folder → {path} or {error}.</summary>
        public string EditorSaveImage(string base64, string name)
        {
            try
            {
                string b64 = base64 ?? ""; int comma = b64.IndexOf(','); if (comma >= 0 && comma < 100) b64 = b64.Substring(comma + 1);
                var bytes = Convert.FromBase64String(b64);
                if (bytes.Length < 8) throw new ArgumentException("empty picture");
                if (bytes.Length > 64 * 1024 * 1024) throw new ArgumentException("that picture is too big (64 MB at most)");
                string ext = System.IO.Path.GetExtension(name ?? "").ToLowerInvariant();
                string sniff = SniffExt(bytes);
                if (sniff.Length == 0) throw new ArgumentException("not a picture (PNG, JPG, WebP, GIF or BMP)");
                if (!PictureExt.Contains(ext) || (ext is ".jpeg" ? ".jpg" : ext) != sniff) ext = sniff;
                string stem = System.IO.Path.GetFileNameWithoutExtension(name ?? "");
                return new JObject { ["path"] = SavePicture(bytes, ext, stem.Length > 0 ? stem : "dropped") }.ToString(Formatting.None);
            }
            catch (Exception ex) { return new JObject { ["error"] = ex.Message }.ToString(Formatting.None); }
        }

        private static string SniffExt(byte[] b)
        {
            if (b.Length >= 8 && b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G') return ".png";
            if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return ".jpg";
            if (b.Length >= 6 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8') return ".gif";
            if (b.Length >= 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F' && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P') return ".webp";
            if (b.Length >= 2 && b[0] == 'B' && b[1] == 'M') return ".bmp";
            return "";
        }

        /// <summary>Saves picture bytes into the project's media folder once (same bytes → same file).</summary>
        private static string SavePicture(byte[] bytes, string ext, string stem)
        {
            string dir = EditorProjectStore.AssetsDir(EditorProjectStore.CurrentId);
            string hash;
            using (var sha = System.Security.Cryptography.SHA1.Create()) hash = Convert.ToHexString(sha.ComputeHash(bytes)).Substring(0, 10).ToLowerInvariant();
            var clean = new string((stem ?? "").Select(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '_').ToArray()).Trim('_');
            if (clean.Length > 40) clean = clean.Substring(0, 40);
            if (clean.Length == 0) clean = "picture";
            string path = System.IO.Path.Combine(dir, clean + "_" + hash + ext);
            if (!System.IO.File.Exists(path)) { System.IO.File.WriteAllBytes(path + ".tmp", bytes); System.IO.File.Move(path + ".tmp", path, true); }
            MainForm.EditorAllowSet[path] = 0;
            return path;
        }

        /// <summary>The window's drawing of a text item (PNG, base64) for the render engine. key = {text, bw, bh, unit}.</summary>
        public string EditorTextPng(string keyJson, string pngBase64)
        {
            try
            {
                var k = JObject.Parse(keyJson);
                var text = k["text"] as JObject ?? new JObject();
                int bw = (int?)k["bw"] ?? 0, bh = (int?)k["bh"] ?? 0, unit = (int?)k["unit"] ?? 0;
                string b64 = pngBase64 ?? ""; int comma = b64.IndexOf(','); if (comma >= 0) b64 = b64.Substring(comma + 1);
                return EditorEngineProject.StoreUiPng(EditorProjectStore.CurrentId, text, bw, bh, unit, Convert.FromBase64String(b64));
            }
            catch (Exception ex) { DiagLog.Line("EDITOR", "text png failed: " + ex.Message); return ""; }
        }
        /// <summary>The cache key the window must use for a text picture (so it can skip uploading one we already have).</summary>
        public string EditorTextKey(string keyJson)
        {
            try
            {
                var k = JObject.Parse(keyJson);
                string key = EditorEngineProject.TextKey(k["text"] as JObject ?? new JObject(), (int?)k["bw"] ?? 0, (int?)k["bh"] ?? 0, (int?)k["unit"] ?? 0);
                bool have = System.IO.File.Exists(EditorEngineProject.TextPngPath(EditorProjectStore.CurrentId, key));
                return new JObject { ["key"] = key, ["have"] = have }.ToString(Formatting.None);
            }
            catch { return "{}"; }
        }

        // ── exports / render queue ──
        public string EditorExport(string optsJson)
        {
            try
            {
                var o = JObject.Parse(string.IsNullOrWhiteSpace(optsJson) ? "{}" : optsJson);
                var job = EditorJobs.Enqueue(o, (string?)o["kind"] == "share" ? "share" : "export");
                return EditorJobs.JobJson(job).ToString(Formatting.None);
            }
            catch (Exception ex) { return new JObject { ["error"] = ex.Message }.ToString(Formatting.None); }
        }
        public string EditorJobList() => EditorJobs.ListJson().ToString(Formatting.None);
        public bool EditorCancelJob(string id) => EditorJobs.Cancel(string.IsNullOrEmpty(id) ? null : id);
        public bool EditorRemoveJob(string id) => EditorJobs.Remove(id ?? "");
        public void EditorClearJobs() => EditorJobs.ClearFinished();

        // ── automatic captions ──
        /// <summary>Listen to a clip (source: auto | mic | chat | game) and add its captions as one undo step. Progress →
        /// window.onEditorCaptionsProgress(itemId, phase, p); result → onEditorCaptions(track, cues, style, info) or
        /// onEditorCaptionsFailed(itemId, error).</summary>
        public void EditorGenerateCaptions(string itemId, string source)
        {
            Task.Run(() => EditorCaptionsGen.GenerateAsync(string.IsNullOrEmpty(itemId) ? null : itemId, source, "ui", System.Threading.CancellationToken.None));
        }
        public bool EditorCancelCaptions() => EditorCaptionsGen.Cancel();
        public bool EditorCaptionsReady() => EditorTranscriber.Ready;

        // ── Settings > Automatic captions (off by default; the speech model is downloaded only when it is on) ──
        private static JObject SpeechInfo() => new JObject
        {
            ["enabled"] = EditorCaptionsGen.Enabled, ["onDisk"] = EditorTranscriber.Ready, ["bytes"] = EditorTranscriber.DiskBytes(),
            ["downloadBytes"] = EditorTranscriber.DownloadBytes, ["installing"] = EditorTranscriber.Installing,
            ["downloads"] = EditorTranscriber.DownloadsStarted, ["busy"] = EditorCaptionsGen.Busy,
        };
        public string EditorSpeechModelInfo() => SpeechInfo().ToString(Formatting.None);
        /// <summary>The window's setting (state.settings.autoCaptions). Turning it off stops nothing that runs, but no
        /// new download or recognition starts.</summary>
        public string EditorSetAutoCaptions(bool on) { EditorCaptionsGen.EnabledOverride = on; return SpeechInfo().ToString(Formatting.None); }
        /// <summary>Download the speech tools now (only when the setting is on). Progress → window.onSpeechModel(state, p, info)
        /// with state "download" | "done" | "failed".</summary>
        public bool EditorInstallSpeechModel()
        {
            if (!EditorCaptionsGen.Enabled) return false;
            Task.Run(async () =>
            {
                void Say(string st, double p) => PostToWeb("window.onSpeechModel && window.onSpeechModel(" + JsonConvert.SerializeObject(st) + "," + Math.Round(p, 3).ToString(System.Globalization.CultureInfo.InvariantCulture) + "," + SpeechInfo().ToString(Formatting.None) + ")");
                double last = -1; var gate = new object();
                // reported in order on the download thread (Progress<T> would post them out of order); never goes back
                var prog = new SpeechProgress(v => { lock (gate) { if (v < 1 && v - last < 0.01) return; if (v <= last) return; last = v; } Say("download", v); });
                bool ok = false;
                try { Say("download", 0); ok = await EditorTranscriber.EnsureAsync(prog, System.Threading.CancellationToken.None); } catch { ok = false; }
                Say(ok ? "done" : "failed", ok ? 1 : 0);
            });
            return true;
        }
        private sealed class SpeechProgress : IProgress<double>
        {
            private readonly Action<double> _a; public SpeechProgress(Action<double> a) { _a = a; }
            public void Report(double v) => _a(v);
        }
        /// <summary>Settings: "Remove speech model" deletes %APPDATA%\SpartaClips\tools\whisper (only that folder) and
        /// switches automatic captions off. False while captions are being made or downloaded.</summary>
        public string EditorRemoveSpeechModel()
        {
            bool ok = !EditorCaptionsGen.Busy && EditorTranscriber.RemoveTools();
            if (ok) EditorCaptionsGen.EnabledOverride = false;
            var o = SpeechInfo(); o["removed"] = ok; return o.ToString(Formatting.None);
        }
#if CDP_HOOK
        /// <summary>Tests only: point the speech tools at another folder and download URLs (a local server), or put them
        /// back ({} = the real ones). "saved": true forgets the window's choice so the saved setting counts again.</summary>
        public string EditorSpeechTestRedirect(string json)
        {
            var o = JObject.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            EditorTranscriber.ToolDir = (string?)o["toolDir"] ?? System.IO.Path.Combine(EditorHost.AppDataDir, "tools", "whisper");
            EditorTranscriber.ModelUrl = (string?)o["modelUrl"] ?? "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/" + EditorTranscriber.ModelFile;
            EditorTranscriber.VadUrl = (string?)o["vadUrl"] ?? "https://huggingface.co/ggml-org/whisper-vad/resolve/main/" + EditorTranscriber.VadFile;
            EditorTranscriber.BuildZipUrl = (string?)o["buildZipUrl"];
            if ((bool?)o["saved"] == true) EditorCaptionsGen.EnabledOverride = null;
            var r = SpeechInfo(); r["toolDir"] = EditorTranscriber.ToolDir; r["savedSetting"] = AppConfig.AutoCaptions(); return r.ToString(Formatting.None);
        }
        /// <summary>Tests only: the window's bounds, state, fullscreen flag and monitor; with {state, x, y, w, h} it
        /// first puts the window there (state "Normal", "Maximized" or "Minimized"; Bounds are the normal bounds).</summary>
        public string EditorTestWindow(string json)
        {
            var o = JObject.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            if (o["state"] != null)
            {
                _form.WindowState = System.Windows.Forms.FormWindowState.Normal;
                if (o["w"] != null) _form.Bounds = new System.Drawing.Rectangle((int)o["x"]!, (int)o["y"]!, (int)o["w"]!, (int)o["h"]!);
                if ((string?)o["state"] == "Maximized") _form.WindowState = System.Windows.Forms.FormWindowState.Maximized;
                else if ((string?)o["state"] == "Minimized") _form.WindowState = System.Windows.Forms.FormWindowState.Minimized;
            }
            return _form.WindowInfoJson();
        }
#endif

        // ── editing proxies (smooth scrubbing of big clips; exports always use the originals) ──
        /// <summary>The proxy's URL when it is already built, else "".</summary>
        public string EditorCachedProxy(string path)
        {
            try { var p = EditorProxy.CachedProxy(path); return p != null ? MainForm.EditorMediaUrl(p) : ""; } catch { return ""; }
        }
        /// <summary>Build (or find) the proxy → window.onEditorProxy(path, url | "" on failure, progress); progress
        /// updates come with url = null.</summary>
        public void EditorEnsureProxy(string path)
        {
            Task.Run(async () =>
            {
                string js(string? url, double p) => "window.onEditorProxy && window.onEditorProxy(" + JsonConvert.SerializeObject(path) + "," + (url == null ? "null" : JsonConvert.SerializeObject(url)) + "," + p.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + ")";
                long last = 0;
                var prog = new Progress<double>(p => { long now = Environment.TickCount64; if (now - last < 200 && p < 1) return; last = now; try { PostToWeb(js(null, p)); } catch { } });
                string? proxy = null;
                try { proxy = await EditorProxy.EnsureProxyAsync(path, prog, System.Threading.CancellationToken.None); }
                catch (Exception ex) { DiagLog.Line("EDITOR", "proxy failed: " + ex.Message); }
                try { PostToWeb(js(proxy != null ? MainForm.EditorMediaUrl(proxy) : "", proxy != null ? 1 : -1)); } catch { }
            });
        }

        /// <summary>"Render preview": a smooth small render of [t0,t1] → window.onEditorPreviewRendered(url|"", t0, t1).</summary>
        public void EditorRenderPreview(double t0, double t1)
        {
            Task.Run(async () =>
            {
                string url = "";
                try
                {
                    using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(10));
                    string path = await EditorJobs.RenderPreviewAsync(t0, t1, 540, null, cts.Token);
                    url = EditorMediaUrl(path);
                }
                catch (Exception ex) { DiagLog.Line("EDITOR", "preview render failed: " + ex.Message); }
                PostToWeb("window.onEditorPreviewRendered && window.onEditorPreviewRendered(" + JsonConvert.SerializeObject(url) + "," + t0.ToString(System.Globalization.CultureInfo.InvariantCulture) + "," + t1.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")");
            });
        }

        /// <summary>URL the page can load any project file from (photos, music, outside videos, preview renders).</summary>
        public string EditorMediaUrl(string path) => MainForm.EditorMediaUrl(path);

        // ── control API ──
        public string EditorControlInfo() => EditorControlServer.Info().ToString(Formatting.None);
        public string SetEditorControl(string on) => EditorControlServer.SetEnabled(on == "true" || on == "1").ToString(Formatting.None);
        public void EditorRemoteReply(string reqId, string json) => EditorUiLink.Reply(reqId, json);
        public void EditorOpenControlConfig()
        {
            try { if (System.IO.File.Exists(EditorControlServer.ConfigPath)) Run("explorer.exe", "/select,\"" + EditorControlServer.ConfigPath + "\""); } catch { }
        }
    }
}
