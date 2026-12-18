// The multi-clip editor's project model: ONE project in memory, changed only through operations (docs/EDITOR_OPS.md),
// with ONE undo/redo stack shared by the editor window and the control API. Every applied batch is autosaved and
// broadcast (Sink → window.onEditorOps) so an open window shows API edits live. Window-free: exports and the API work
// with the window closed.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    internal static class EditorProjectStore
    {
        /// <summary>Receives every change (payload JSON: {rev, source, label, changed, project, canUndo, canRedo}).
        /// Set by the open window's bridge; null while no window is open.</summary>
        public static Action<string>? Sink;

        public static string ProjectsDir
        {
            get { string d = Path.Combine(AppConfig.Dir, "projects"); try { Directory.CreateDirectory(d); } catch { } return d; }
        }
        public static string AssetsDir(string projectId)
        {
            string d = Path.Combine(ProjectsDir, SafeId(projectId) + ".assets"); try { Directory.CreateDirectory(d); } catch { } return d;
        }

        public static readonly (string name, int w, int h)[] CanvasPresets =
        {
            ("21:9", 3440, 1440), ("16:9", 1920, 1080), ("4:3", 1440, 1080), ("9:16", 1080, 1920), ("1:1", 1080, 1080),
        };

        private static readonly object Gate = new object();
        private static JObject? _proj;
        private static long _rev;
        private sealed class UndoEntry { public string Json = ""; public string Label = ""; public string? Merge; public long At; }
        private static readonly List<UndoEntry> _undo = new List<UndoEntry>(), _redo = new List<UndoEntry>();
        private const int MaxUndo = 300;
        private static Timer? _saveTimer;
        private static int _idSeq = Environment.TickCount & 0xFFFF;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // ───────────────────────────── project lifecycle ─────────────────────────────

        /// <summary>The current project (created on first use: the last edited one, else a new empty one).</summary>
        public static JObject Current
        {
            get { lock (Gate) { EnsureLoaded(); return _proj!; } }
        }
        public static long Rev { get { lock (Gate) return _rev; } }
        public static string CurrentId { get { lock (Gate) { EnsureLoaded(); return (string?)_proj!["id"] ?? ""; } } }

        private static void EnsureLoaded()
        {
            if (_proj != null) return;
            try
            {
                var last = Directory.EnumerateFiles(ProjectsDir, "*.json").Select(f => new FileInfo(f))
                                    .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
                if (last != null) { _proj = Normalize(JObject.Parse(File.ReadAllText(last.FullName))); return; }
            }
            catch (Exception ex) { DiagLog.Line("EDITOR", "load last project failed: " + ex.Message); }
            _proj = NewProjectObject("21:9", null);
        }

        public static JObject NewProjectObject(string? preset, string? name)
        {
            var (pn, w, h) = CanvasPresets.FirstOrDefault(p => p.name == preset);
            if (pn == null) (pn, w, h) = CanvasPresets[0];
            string id = DateTime.Now.ToString("yyyyMMdd-HHmmss", Inv) + "-" + NewId("").TrimStart('-');
            var p = new JObject
            {
                ["version"] = 2,
                ["id"] = id,
                ["name"] = string.IsNullOrWhiteSpace(name) ? "Project " + DateTime.Now.ToString("d MMM HH:mm", Inv) : name,
                ["created"] = DateTimeOffset.Now.ToUnixTimeMilliseconds(),
                ["canvas"] = new JObject { ["w"] = w, ["h"] = h, ["fps"] = 60, ["bg"] = "#000000", ["preset"] = pn },
                ["tracks"] = new JArray
                {
                    new JObject { ["id"] = "v1", ["kind"] = "video", ["name"] = "Video 1" },
                    new JObject { ["id"] = "v2", ["kind"] = "video", ["name"] = "Video 2" },
                    new JObject { ["id"] = "a1", ["kind"] = "audio", ["name"] = "Music" },
                },
                ["items"] = new JArray(),
                ["markers"] = new JArray(),
                ["output"] = new JObject
                {
                    ["loudness"] = new JObject { ["on"] = true, ["lufs"] = -14 },
                    ["variants"] = new JArray(),
                    ["phone"] = new JObject { ["mode"] = "crop" },
                },
            };
            return p;
        }

        /// <summary>Start a new project (saved at once) and make it current. Clears undo.</summary>
        public static JObject NewProject(string? preset, string? name, string source = "ui")
        {
            lock (Gate)
            {
                FlushLocked();
                _proj = NewProjectObject(preset, name);
                _undo.Clear(); _redo.Clear(); _rev++;
                SaveLocked();
                BroadcastLocked(source, "New project", new JArray(), reset: true);
                return _proj;
            }
        }

        public static bool Open(string id, string source = "ui")
        {
            lock (Gate)
            {
                string path = PathOf(id);
                if (!File.Exists(path)) return false;
                JObject p;
                try { p = Normalize(JObject.Parse(File.ReadAllText(path))); } catch (Exception ex) { DiagLog.Line("EDITOR", "open failed: " + ex.Message); return false; }
                FlushLocked();
                _proj = p; _undo.Clear(); _redo.Clear(); _rev++;
                try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch { }   // "last edited" = opened last
                BroadcastLocked(source, "Open project", new JArray(), reset: true);
                return true;
            }
        }

        /// <summary>Delete a saved project (and its assets). Deleting the current one opens the newest other / a new one.</summary>
        public static bool Delete(string id)
        {
            lock (Gate)
            {
                string path = PathOf(id);
                bool ok = false;
                try { if (File.Exists(path)) { File.Delete(path); ok = true; } } catch { }
                try { string a = Path.Combine(ProjectsDir, SafeId(id) + ".assets"); if (Directory.Exists(a)) Directory.Delete(a, true); } catch { }
                if (_proj != null && (string?)_proj["id"] == id)
                {
                    if (_saveTimer != null) { _saveTimer.Dispose(); _saveTimer = null; }
                    _proj = null; EnsureLoaded(); _undo.Clear(); _redo.Clear(); _rev++;
                    BroadcastLocked("ui", "Open project", new JArray(), reset: true);
                }
                return ok;
            }
        }

        public static JArray List()
        {
            var arr = new JArray();
            string? cur; lock (Gate) cur = (string?)_proj?["id"];
            foreach (var f in Directory.EnumerateFiles(ProjectsDir, "*.json").Select(f => new FileInfo(f)).OrderByDescending(f => f.LastWriteTimeUtc))
            {
                try
                {
                    var o = JObject.Parse(File.ReadAllText(f.FullName));
                    var items = o["items"] as JArray;
                    arr.Add(new JObject
                    {
                        ["id"] = (string?)o["id"] ?? Path.GetFileNameWithoutExtension(f.Name),
                        ["name"] = (string?)o["name"] ?? "",
                        ["modified"] = new DateTimeOffset(f.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                        ["items"] = items?.Count ?? 0,
                        ["duration"] = Duration(o),
                        ["preset"] = (string?)o["canvas"]?["preset"] ?? "",
                        ["current"] = (string?)o["id"] == cur,
                        ["thumb"] = items?.OfType<JObject>().Select(i => (string?)i["clip"]).FirstOrDefault(c => !string.IsNullOrEmpty(c)) ?? "",
                    });
                }
                catch { }
            }
            return arr;
        }

        private static string PathOf(string id) => Path.Combine(ProjectsDir, SafeId(id) + ".json");
        private static string SafeId(string id) => new string((id ?? "").Where(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_').ToArray());

        /// <summary>Fill missing top-level parts of a loaded project (older files, hand-written JSON).</summary>
        private static JObject Normalize(JObject p)
        {
            if (p["id"] == null) p["id"] = DateTime.Now.ToString("yyyyMMdd-HHmmss", Inv) + NewId("");
            if (p["name"] == null) p["name"] = "Project";
            if (p["canvas"] is not JObject) p["canvas"] = new JObject { ["w"] = 3440, ["h"] = 1440, ["fps"] = 60, ["bg"] = "#000000", ["preset"] = "21:9" };
            if (p["tracks"] is not JArray) p["tracks"] = new JArray(new JObject { ["id"] = "v1", ["kind"] = "video", ["name"] = "Video 1" });
            if (p["items"] is not JArray) p["items"] = new JArray();
            if (p["markers"] is not JArray) p["markers"] = new JArray();
            if (p["output"] is not JObject) p["output"] = new JObject();
            var o = (JObject)p["output"]!;
            if (o["loudness"] is not JObject) o["loudness"] = new JObject { ["on"] = true, ["lufs"] = -14 };
            if (o["variants"] is not JArray) o["variants"] = new JArray();
            if (o["phone"] is not JObject) o["phone"] = new JObject { ["mode"] = "crop" };
            p["version"] = 2;
            return p;
        }

        // ───────────────────────────── apply / undo ─────────────────────────────

        public sealed class ApplyResult
        {
            public bool Ok; public string? Error; public long Rev; public JArray Changed = new JArray(); public JArray Created = new JArray();
            public JObject ToJson() => new JObject { ["ok"] = Ok, ["error"] = Error, ["rev"] = Rev, ["changed"] = Changed, ["created"] = Created, ["canUndo"] = CanUndo, ["canRedo"] = CanRedo };
        }
        public static bool CanUndo { get { lock (Gate) return _undo.Count > 0; } }
        public static bool CanRedo { get { lock (Gate) return _redo.Count > 0; } }

        /// <summary>Apply a batch of ops as ONE undo step (all or nothing). <paramref name="merge"/>: consecutive batches
        /// with the same key within 2 s collapse into one undo step (slider drags, typing).</summary>
        public static ApplyResult Apply(JArray ops, string source, string? label = null, string? merge = null)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var res = new ApplyResult();
                var work = (JObject)_proj!.DeepClone();
                var ctx = new OpCtx(work);
                try
                {
                    foreach (var op in ops.OfType<JObject>()) EditorOps.Run(ctx, op);
                }
                catch (Exception ex)
                {
                    res.Ok = false; res.Error = ex.Message; res.Rev = _rev;
                    return res;
                }
                if (JToken.DeepEquals(work, _proj)) { res.Ok = true; res.Rev = _rev; return res; }

                long now = Environment.TickCount64;
                var top = _undo.Count > 0 ? _undo[^1] : null;
                bool merged = merge != null && top != null && top.Merge == merge && now - top.At < 2000 && _redo.Count == 0;
                if (merged) top!.At = now;
                else
                {
                    _undo.Add(new UndoEntry { Json = _proj.ToString(Formatting.None), Label = label ?? ctx.Label ?? "Edit", Merge = merge, At = now });
                    if (_undo.Count > MaxUndo) _undo.RemoveAt(0);
                }
                _redo.Clear();
                _proj = work;
                _rev++;
                foreach (var id in ctx.Changed.Distinct()) res.Changed.Add(id);
                foreach (var id in ctx.Created) res.Created.Add(id);
                res.Ok = true; res.Rev = _rev;
                ScheduleSaveLocked();
                BroadcastLocked(source, label ?? ctx.Label ?? "Edit", res.Changed);
                return res;
            }
        }

        public static ApplyResult Undo(string source) => Step(source, _undo, _redo, "Undo");
        public static ApplyResult Redo(string source) => Step(source, _redo, _undo, "Redo");
        private static ApplyResult Step(string source, List<UndoEntry> from, List<UndoEntry> to, string what)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var res = new ApplyResult { Rev = _rev };
                if (from.Count == 0) { res.Ok = false; res.Error = "nothing to " + what.ToLowerInvariant(); return res; }
                var e = from[^1]; from.RemoveAt(from.Count - 1);
                var prev = _proj!;
                var next = JObject.Parse(e.Json);
                to.Add(new UndoEntry { Json = prev.ToString(Formatting.None), Label = e.Label, At = 0 });
                // keep the playhead/view where the user is (not part of the edit history)
                if (prev["ui"] != null) next["ui"] = prev["ui"]!.DeepClone();
                _proj = next; _rev++;
                foreach (var id in DiffIds(prev, next)) res.Changed.Add(id);
                res.Ok = true; res.Rev = _rev;
                ScheduleSaveLocked();
                BroadcastLocked(source, what + " " + e.Label, res.Changed);
                return res;
            }
        }

        /// <summary>Not an edit (no undo step): remembered playhead / zoom, saved with the project.</summary>
        public static void SetUiState(JObject ui)
        {
            lock (Gate)
            {
                EnsureLoaded();
                var cur = _proj!["ui"] as JObject ?? new JObject();
                cur.Merge(ui, new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Replace });
                _proj["ui"] = cur;
                ScheduleSaveLocked();
            }
        }

        private static IEnumerable<string> DiffIds(JObject a, JObject b)
        {
            var ia = AllItems(a).ToDictionary(i => (string?)i["id"] ?? "", i => i);
            var ib = AllItems(b).ToDictionary(i => (string?)i["id"] ?? "", i => i);
            foreach (var k in ia.Keys.Union(ib.Keys))
                if (!ia.TryGetValue(k, out var x) || !ib.TryGetValue(k, out var y) || !JToken.DeepEquals(x, y)) yield return k;
        }

        /// <summary>Timeline items plus the cues inside caption tracks.</summary>
        public static IEnumerable<JObject> AllItems(JObject p)
        {
            foreach (var i in (p["items"] as JArray ?? new JArray()).OfType<JObject>()) yield return i;
            foreach (var t in (p["tracks"] as JArray ?? new JArray()).OfType<JObject>())
                if ((string?)t["kind"] == "captions" && t["items"] is JArray ci)
                    foreach (var c in ci.OfType<JObject>()) yield return c;
        }

        public static double Duration(JObject p)
        {
            double end = 0;
            foreach (var i in AllItems(p)) end = Math.Max(end, ((double?)i["start"] ?? 0) + ((double?)i["dur"] ?? 0));
            return Math.Round(end, 6);
        }

        public static string NewId(string prefix) => prefix + (Interlocked.Increment(ref _idSeq) & 0xFFFFF).ToString("x", Inv) + Guid.NewGuid().ToString("N").Substring(0, 3);

        // ───────────────────────────── save / broadcast ─────────────────────────────

        private static void ScheduleSaveLocked()
        {
            if (_saveTimer == null) _saveTimer = new Timer(_ => { lock (Gate) SaveLocked(); }, null, 800, Timeout.Infinite);
            else _saveTimer.Change(800, Timeout.Infinite);
        }
        /// <summary>Write a pending autosave now (app exit, project switch).</summary>
        public static void Flush() { lock (Gate) FlushLocked(); }
        private static void FlushLocked()
        {
            if (_saveTimer != null) { _saveTimer.Dispose(); _saveTimer = null; if (_proj != null) SaveLocked(); }
        }
        private static void SaveLocked()
        {
            if (_proj == null) return;
            try
            {
                _proj["modified"] = DateTimeOffset.Now.ToUnixTimeMilliseconds();
                string path = PathOf((string?)_proj["id"] ?? "project");
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, _proj.ToString(Formatting.Indented));
                if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
            }
            catch (Exception ex) { DiagLog.Line("EDITOR", "autosave failed: " + ex.Message); }
        }

        private static void BroadcastLocked(string source, string label, JArray changed, bool reset = false)
        {
            var sink = Sink; if (sink == null || _proj == null) return;
            var payload = new JObject
            {
                ["rev"] = _rev, ["source"] = source, ["label"] = label, ["changed"] = changed, ["reset"] = reset,
                ["canUndo"] = _undo.Count > 0, ["canRedo"] = _redo.Count > 0,
                ["undoLabel"] = _undo.Count > 0 ? _undo[^1].Label : "", ["redoLabel"] = _redo.Count > 0 ? _redo[^1].Label : "",
                ["project"] = _proj.DeepClone(),
            };
            string json = payload.ToString(Formatting.None);
            try { sink(json); } catch { }
        }

        /// <summary>Full state for a window that just opened: {rev, project, canUndo, canRedo, ...}.</summary>
        public static string StateJson()
        {
            lock (Gate)
            {
                EnsureLoaded();
                return new JObject
                {
                    ["rev"] = _rev, ["canUndo"] = _undo.Count > 0, ["canRedo"] = _redo.Count > 0,
                    ["undoLabel"] = _undo.Count > 0 ? _undo[^1].Label : "", ["redoLabel"] = _redo.Count > 0 ? _redo[^1].Label : "",
                    ["project"] = _proj!.DeepClone(),
                }.ToString(Formatting.None);
            }
        }

        public sealed class OpCtx
        {
            public readonly JObject P;
            public readonly List<string> Changed = new List<string>();
            public readonly List<string> Created = new List<string>();
            public string? Label;
            public OpCtx(JObject p) { P = p; }
        }
    }
}
