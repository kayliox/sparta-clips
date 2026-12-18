// Editor operations: the ONLY way a project changes (UI, control API and tests all send these). Each op works on a
// working copy inside EditorProjectStore.Apply; a throw rejects the whole batch. Op reference: docs/EDITOR_OPS.md.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    internal static class EditorOps
    {
        private const double MinDur = 1.0 / 240;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static readonly string[] TransitionTypes =
        {
            "fade", "fadeblack", "fadewhite", "wipeleft", "wiperight", "wipeup", "wipedown",
            "slideleft", "slideright", "slideup", "slidedown", "circleopen", "circleclose", "dissolve", "zoomin"
        };
        public static readonly string[] LayoutPresets =
        {
            "full", "left", "right", "top", "bottom", "grid", "side", "stack", "pip-tl", "pip-tr", "pip-bl", "pip-br", "center"
        };

        public static void Run(EditorProjectStore.OpCtx c, JObject op)
        {
            string name = ((string?)op["op"] ?? "").Trim().ToLowerInvariant();
            switch (name)
            {
                case "add_track": AddTrack(c, op); break;
                case "update_track": UpdateTrack(c, op); break;
                case "delete_track": DeleteTrack(c, op); break;
                case "move_track": MoveTrack(c, op); break;
                case "add_item": AddItem(c, op); break;
                case "update_item": UpdateItem(c, op); break;
                case "move_item": MoveItem(c, op); break;
                case "trim_item": TrimItem(c, op); break;
                case "split_item": SplitItem(c, op); break;
                case "delete_items": DeleteItems(c, op); break;
                case "duplicate_items": DuplicateItems(c, op); break;
                case "set_transition": SetTransition(c, op); break;
                case "layout": Layout(c, op); break;
                case "set_canvas": SetCanvas(c, op); break;
                case "set_project": SetProject(c, op); break;
                case "add_marker": AddMarker(c, op); break;
                case "update_marker": UpdateMarker(c, op); break;
                case "delete_marker": DeleteMarker(c, op); break;
                case "set_keyframe": SetKeyframe(c, op); break;
                case "delete_keyframe": DeleteKeyframe(c, op); break;
                case "phone_layout": PhoneLayout(c, op); break;
                case "add_caption": AddCaption(c, op); break;
                case "set_captions": SetCaptions(c, op); break;
                default: throw new ArgumentException("unknown op '" + name + "'");
            }
        }

        // ───────────────────────────── helpers ─────────────────────────────

        private static JArray Tracks(EditorProjectStore.OpCtx c) => (JArray)c.P["tracks"]!;
        private static JArray Items(EditorProjectStore.OpCtx c) => (JArray)c.P["items"]!;
        private static JObject Canvas(EditorProjectStore.OpCtx c) => (JObject)c.P["canvas"]!;

        private static JObject Track(EditorProjectStore.OpCtx c, string? id)
            => Tracks(c).OfType<JObject>().FirstOrDefault(t => (string?)t["id"] == id) ?? throw new ArgumentException("no track '" + id + "'");

        /// <summary>An item (timeline item or a caption cue) and the array that holds it.</summary>
        private static (JObject item, JArray owner, JObject? captionTrack) Find(EditorProjectStore.OpCtx c, string? id)
        {
            if (string.IsNullOrEmpty(id)) throw new ArgumentException("missing item id");
            foreach (var i in Items(c).OfType<JObject>()) if ((string?)i["id"] == id) return (i, Items(c), null);
            foreach (var t in Tracks(c).OfType<JObject>())
                if ((string?)t["kind"] == "captions" && t["items"] is JArray ci)
                    foreach (var i in ci.OfType<JObject>()) if ((string?)i["id"] == id) return (i, ci, t);
            throw new ArgumentException("no item '" + id + "'");
        }

        private static bool IdTaken(EditorProjectStore.OpCtx c, string id)
            => EditorProjectStore.AllItems(c.P).Any(i => (string?)i["id"] == id) || Tracks(c).OfType<JObject>().Any(t => (string?)t["id"] == id);

        private static string FreshId(EditorProjectStore.OpCtx c, string prefix)
        {
            string id; do id = EditorProjectStore.NewId(prefix); while (IdTaken(c, id)); return id;
        }

        private static double D(JToken? t, double def)
        {
            if (t == null || t.Type == JTokenType.Null) return def;
            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float) { double v = t.Value<double>(); return double.IsFinite(v) ? v : def; }
            return double.TryParse(t.ToString(), NumberStyles.Float, Inv, out var d) && double.IsFinite(d) ? d : def;
        }
        private static double Need(JObject op, string key)
        {
            var v = D(op[key], double.NaN);
            if (double.IsNaN(v)) throw new ArgumentException("'" + key + "' is required (a number)");
            return v;
        }
        private static double R(double v) => Math.Round(v, 6);
        private static string Kind(JObject item) => ((string?)item["type"] ?? "video").ToLowerInvariant();
        private static bool IsVisual(JObject item) => Kind(item) is "video" or "image" or "text";
        private static string TrackKind(JObject t) => ((string?)t["kind"] ?? "video").ToLowerInvariant();

        private static void Touch(EditorProjectStore.OpCtx c, JObject item) { var id = (string?)item["id"]; if (id != null) c.Changed.Add(id); }

        /// <summary>Deep-merge <paramref name="set"/> into <paramref name="target"/>; a null value removes the key.</summary>
        /// <summary>The child object under key, created when missing. (Never "x = p[k] ?? new; p[k] = x": assigning a token
        /// that already has a parent makes Json.NET store a CLONE, so later edits to x would be lost.)</summary>
        private static JObject Child(JObject parent, string key)
        {
            if (parent[key] is JObject o) return o;
            var n = new JObject(); parent[key] = n; return n;
        }

        public static void Merge(JObject target, JObject set)
        {
            foreach (var p in set.Properties())
            {
                if (p.Value.Type == JTokenType.Null) { target.Remove(p.Name); continue; }
                if (p.Value is JObject so && target[p.Name] is JObject to && !IsWholeValue(p.Name)) { Merge(to, so); continue; }
                target[p.Name] = p.Value.DeepClone();
            }
        }
        // fields that are always replaced whole (a partial rect / keyframe list would be meaningless)
        private static bool IsWholeValue(string key) => key is "crop" or "box" or "ramp" or "words" or "pos";

        /// <summary>Speed (source seconds per timeline second) at item-local time t.</summary>
        public static double SpeedAt(JObject item, double t)
        {
            if (item["ramp"] is JArray ramp && ramp.Count > 0)
            {
                var pts = ramp.OfType<JObject>().Select(k => (t: D(k["t"], 0), v: Math.Clamp(D(k["v"], 1), 0.05, 8), ease: (string?)k["ease"] ?? "linear"))
                              .OrderBy(k => k.t).ToList();
                if (t <= pts[0].t) return pts[0].v;
                for (int i = 1; i < pts.Count; i++)
                    if (t <= pts[i].t)
                    {
                        double span = pts[i].t - pts[i - 1].t, f = span > 0 ? (t - pts[i - 1].t) / span : 1;
                        return pts[i - 1].v + (pts[i].v - pts[i - 1].v) * Ease(pts[i].ease, f);
                    }
                return pts[^1].v;
            }
            return Math.Clamp(D(item["speed"], 1), 0.05, 8);
        }
        /// <summary>Source seconds consumed from the item start to item-local time t (integral of the speed).</summary>
        public static double SourceOffset(JObject item, double t)
        {
            if (t <= 0) return 0;
            if (!(item["ramp"] is JArray r && r.Count > 0)) return t * SpeedAt(item, 0);
            int n = Math.Clamp((int)Math.Ceiling(t * 240), 8, 20000);
            double h = t / n, sum = 0;
            for (int i = 0; i < n; i++) sum += SpeedAt(item, (i + 0.5) * h) * h;
            return sum;
        }
        public static double Ease(string ease, double f)
        {
            f = Math.Clamp(f, 0, 1);
            return ease switch
            {
                "in" => f * f * f,
                "out" => 1 - Math.Pow(1 - f, 3),
                "inout" => f < 0.5 ? 4 * f * f * f : 1 - Math.Pow(-2 * f + 2, 3) / 2,
                "hold" => f >= 1 ? 1 : 0,
                _ => f,
            };
        }

        /// <summary>Longest timeline length the item can have from its current in-point (source bound), or +inf.</summary>
        private static double MaxDur(JObject item)
        {
            double srcDur = D(item["srcDur"], 0);
            string k = Kind(item);
            if ((k != "video" && k != "audio") || srcDur <= 0) return double.PositiveInfinity;
            double left = srcDur - D(item["in"], 0);
            if (left <= 0) return MinDur;
            if (!(item["ramp"] is JArray r && r.Count > 0)) return left / SpeedAt(item, 0);
            // with a ramp: walk forward until the source runs out
            double t = 0, used = 0, h = 1.0 / 240;
            while (used < left && t < 36000) { used += SpeedAt(item, t + h / 2) * h; t += h; }
            return t;
        }

        // ───────────────────────────── tracks ─────────────────────────────

        private static void AddTrack(EditorProjectStore.OpCtx c, JObject op)
        {
            var t = op["track"] as JObject ?? new JObject();
            string kind = ((string?)t["kind"] ?? (string?)op["kind"] ?? "video").ToLowerInvariant();
            if (kind != "video" && kind != "audio" && kind != "captions") throw new ArgumentException("track kind must be video, audio or captions");
            string id = (string?)t["id"] ?? "";
            if (id.Length == 0 || IdTaken(c, id))
            {
                string pre = kind == "video" ? "v" : kind == "audio" ? "a" : "c";
                int n = 1; while (IdTaken(c, pre + n)) n++; id = pre + n;
            }
            var track = (JObject)t.DeepClone();
            track["id"] = id; track["kind"] = kind;
            if (track["name"] == null)
                track["name"] = kind == "video" ? "Video " + (Tracks(c).OfType<JObject>().Count(x => TrackKind(x) == "video") + 1)
                              : kind == "audio" ? "Audio " + (Tracks(c).OfType<JObject>().Count(x => TrackKind(x) == "audio") + 1) : "Captions";
            if (kind == "captions")
            {
                if (track["items"] is not JArray) track["items"] = new JArray();
                if (track["style"] is not JObject) track["style"] = DefaultCaptionStyle();
            }
            var tracks = Tracks(c);
            int index = op["index"] != null ? Math.Clamp((int)D(op["index"], tracks.Count), 0, tracks.Count) : -1;
            if (index < 0)
            {
                // video: above the topmost video track; audio / captions: at the end
                if (kind == "video") { int last = -1; for (int i = 0; i < tracks.Count; i++) if (TrackKind((JObject)tracks[i]) == "video") last = i; index = last + 1; }
                else index = tracks.Count;
            }
            tracks.Insert(index, track);
            c.Created.Add(id); c.Changed.Add(id);
            c.Label ??= "Add track";
        }

        public static JObject DefaultCaptionStyle() => new JObject
        {
            ["font"] = "Segoe UI", ["size"] = 0.055, ["color"] = "#ffffff", ["bold"] = true,
            ["outline"] = new JObject { ["on"] = true, ["color"] = "#000000", ["width"] = 0.12 },
            ["bg"] = new JObject { ["on"] = false, ["color"] = "#000000", ["opacity"] = 0.55 },
            ["pos"] = new JObject { ["x"] = 0.5, ["y"] = 0.86 }, ["align"] = "center", ["highlight"] = "#ffd23f",
        };

        private static void UpdateTrack(EditorProjectStore.OpCtx c, JObject op)
        {
            var t = Track(c, (string?)op["id"]);
            if (op["set"] is not JObject set) throw new ArgumentException("'set' must be an object");
            set = (JObject)set.DeepClone(); set.Remove("id"); set.Remove("kind"); set.Remove("items");
            Merge(t, set);
            c.Changed.Add((string)t["id"]!);
            c.Label ??= "Track settings";
        }

        private static void DeleteTrack(EditorProjectStore.OpCtx c, JObject op)
        {
            var t = Track(c, (string?)op["id"]);
            string id = (string)t["id"]!;
            foreach (var i in Items(c).OfType<JObject>().Where(i => (string?)i["track"] == id).ToList()) { Touch(c, i); i.Remove(); }
            t.Remove();
            c.Changed.Add(id);
            c.Label ??= "Delete track";
        }

        private static void MoveTrack(EditorProjectStore.OpCtx c, JObject op)
        {
            var t = Track(c, (string?)op["id"]);
            var tracks = Tracks(c);
            int to = Math.Clamp((int)Need(op, "index"), 0, tracks.Count - 1);
            t.Remove(); tracks.Insert(to, t);
            c.Changed.Add((string)t["id"]!);
            c.Label ??= "Reorder tracks";
        }

        // ───────────────────────────── items ─────────────────────────────

        private static void AddItem(EditorProjectStore.OpCtx c, JObject op)
        {
            var src = op["item"] as JObject ?? throw new ArgumentException("'item' must be an object");
            var it = (JObject)src.DeepClone();
            string kind = Kind(it);
            if (kind == "caption") { AddCaptionObj(c, it, (string?)op["track"] ?? (string?)it["track"]); return; }
            if (kind != "video" && kind != "image" && kind != "text" && kind != "audio") throw new ArgumentException("item type must be video, image, text or audio");
            it["type"] = kind;
            string? trackId = (string?)it["track"];
            JObject track;
            if (string.IsNullOrEmpty(trackId))
            {
                string want = kind == "audio" ? "audio" : "video";
                track = Tracks(c).OfType<JObject>().FirstOrDefault(t => TrackKind(t) == want)
                        ?? throw new ArgumentException("the project has no " + want + " track (add_track first)");
            }
            else track = Track(c, trackId);
            if ((kind == "audio") != (TrackKind(track) == "audio") || TrackKind(track) == "captions")
                throw new ArgumentException(kind + " items go on " + (kind == "audio" ? "audio" : "video") + " tracks, not '" + (string?)track["id"] + "'");
            it["track"] = (string)track["id"]!;
            string id = (string?)it["id"] ?? "";
            if (id.Length == 0 || IdTaken(c, id)) id = FreshId(c, kind == "audio" ? "m" : kind == "text" ? "t" : "i");
            it["id"] = id;
            if (kind != "text" && string.IsNullOrWhiteSpace((string?)it["src"])) throw new ArgumentException("'src' (a file path) is required");

            it["start"] = R(Math.Max(0, D(it["start"], 0)));
            double defDur = kind == "text" ? 4 : kind == "image" ? 5 : D(it["srcDur"], 0) > 0 ? (D(it["srcDur"], 0) - D(it["in"], 0)) / Math.Clamp(D(it["speed"], 1), 0.05, 8) : 5;
            it["dur"] = R(Math.Max(MinDur, D(it["dur"], defDur)));
            if (kind == "video" || kind == "audio") it["in"] = R(Math.Max(0, D(it["in"], 0)));
            if (kind == "audio")
            {
                it["vol"] = D(it["vol"], 1);
                if (it["fadeIn"] == null) it["fadeIn"] = 0;
                if (it["fadeOut"] == null) it["fadeOut"] = 0;
            }
            else
            {
                if (it["crop"] is not JObject) it["crop"] = Rect(0, 0, 1, 1);
                if (it["box"] is not JObject) it["box"] = kind == "text" ? Rect(0.1, 0.72, 0.8, 0.16) : Rect(0, 0, 1, 1);
                if (it["fit"] == null) it["fit"] = kind == "text" ? "fill" : "contain";
                if (it["opacity"] == null) it["opacity"] = 1;
                if (it["fadeIn"] == null) it["fadeIn"] = kind == "text" ? 0.25 : 0;
                if (it["fadeOut"] == null) it["fadeOut"] = kind == "text" ? 0.25 : 0;
                if (kind == "video")
                {
                    if (it["speed"] == null) it["speed"] = 1;
                    var au = it["audio"] as JObject ?? new JObject();
                    if (au["game"] is not JObject) au["game"] = new JObject { ["on"] = true, ["vol"] = 1 };
                    string srcPath = (string?)it["src"] ?? "";
                    foreach (var side in new[] { "mic", "chat" })
                    {
                        if (au[side] is JObject) continue;
                        string p = srcPath.Length > 0 ? (side == "mic" ? ClipRecorder.MicSidecar(srcPath) : ClipRecorder.ChatSidecar(srcPath)) : "";
                        bool exists = false; try { exists = p.Length > 0 && System.IO.File.Exists(p); } catch { }
                        au[side] = exists ? new JObject { ["on"] = true, ["vol"] = 1, ["path"] = p } : new JObject { ["on"] = false, ["vol"] = 1 };
                    }
                    it["audio"] = au;
                }
                if (kind == "text")
                {
                    var tx = it["text"] as JObject ?? new JObject();
                    var def = DefaultTextStyle();
                    foreach (var p in def.Properties()) if (tx[p.Name] == null) tx[p.Name] = p.Value.DeepClone();
                    it["text"] = tx;
                }
            }
            if (kind == "video" || kind == "audio")
            {
                double max = MaxDur(it);
                if ((double)it["dur"]! > max + 1e-6) it["dur"] = R(Math.Max(MinDur, max));
            }
            Items(c).Add(it);
            c.Created.Add(id); c.Changed.Add(id);
            c.Label ??= kind == "text" ? "Add text" : kind == "audio" ? "Add music" : kind == "image" ? "Add photo" : "Add clip";
        }

        public static JObject DefaultTextStyle() => new JObject
        {
            ["value"] = "Your text", ["font"] = "Segoe UI", ["size"] = 0.075, ["bold"] = true, ["italic"] = false,
            ["color"] = "#ffffff", ["align"] = "center", ["valign"] = "middle", ["lineHeight"] = 1.15,
            ["outline"] = new JObject { ["on"] = true, ["color"] = "#000000", ["width"] = 0.1 },
            ["shadow"] = new JObject { ["on"] = true, ["color"] = "#000000", ["blur"] = 0.25, ["x"] = 0.03, ["y"] = 0.05, ["opacity"] = 0.6 },
            ["bg"] = new JObject { ["on"] = false, ["color"] = "#000000", ["opacity"] = 0.55, ["pad"] = 0.3, ["radius"] = 0.25 },
        };

        private static JObject Rect(double x, double y, double w, double h) => new JObject { ["x"] = R(x), ["y"] = R(y), ["w"] = R(w), ["h"] = R(h) };

        private static void UpdateItem(EditorProjectStore.OpCtx c, JObject op)
        {
            var (it, _, ctrack) = Find(c, (string?)op["id"]);
            if (op["set"] is not JObject set) throw new ArgumentException("'set' must be an object");
            set = (JObject)set.DeepClone(); set.Remove("id"); set.Remove("type");
            if (set["track"] != null && ctrack == null)
            {
                var t = Track(c, (string?)set["track"]);
                if ((Kind(it) == "audio") != (TrackKind(t) == "audio") || TrackKind(t) == "captions") throw new ArgumentException("that item can't go on track '" + (string?)t["id"] + "'");
            }
            else set.Remove("track");
            if (set["trans"] is JObject tr && tr["type"] != null && !TransitionTypes.Contains((string?)tr["type"])) throw new ArgumentException("unknown transition '" + (string?)tr["type"] + "'");
            Merge(it, set);
            if (it["start"] != null) it["start"] = R(Math.Max(0, D(it["start"], 0)));
            if (it["dur"] != null) it["dur"] = R(Math.Max(MinDur, D(it["dur"], 1)));
            if (it["speed"] != null) it["speed"] = Math.Clamp(D(it["speed"], 1), 0.1, 4);
            Touch(c, it);
            c.Label ??= "Edit " + Kind(it);
        }

        private static void MoveItem(EditorProjectStore.OpCtx c, JObject op)
        {
            var (it, _, ctrack) = Find(c, (string?)op["id"]);
            if (op["start"] != null) it["start"] = R(Math.Max(0, Need(op, "start")));
            if (op["track"] != null && ctrack == null)
            {
                var t = Track(c, (string?)op["track"]);
                if ((Kind(it) == "audio") != (TrackKind(t) == "audio") || TrackKind(t) == "captions") throw new ArgumentException("that item can't go on track '" + (string?)t["id"] + "'");
                it["track"] = (string)t["id"]!;
            }
            Touch(c, it);
            c.Label ??= "Move";
        }

        private static void TrimItem(EditorProjectStore.OpCtx c, JObject op)
        {
            var (it, _, _) = Find(c, (string?)op["id"]);
            string edge = ((string?)op["edge"] ?? "").ToLowerInvariant();
            double t = Need(op, "t");
            double start = D(it["start"], 0), dur = D(it["dur"], 1), end = start + dur;
            string k = Kind(it);
            bool hasSrc = k == "video" || k == "audio";
            if (edge == "start" || edge == "in")
            {
                t = Math.Min(t, end - MinDur);
                t = Math.Max(t, 0);
                double delta = t - start;
                if (hasSrc)
                {
                    double inP = D(it["in"], 0);
                    double srcDelta = delta >= 0 ? EditorOps.SourceOffset(it, delta) : -SourceOffsetBack(it, -delta);
                    if (inP + srcDelta < 0) { srcDelta = -inP; delta = -SourceToTimeBack(it, inP); t = start + delta; }
                    it["in"] = R(Math.Max(0, inP + srcDelta));
                }
                it["start"] = R(t);
                it["dur"] = R(end - t);
                ShiftKeys(it, -delta);
            }
            else if (edge == "end" || edge == "out")
            {
                double nd = Math.Max(MinDur, t - start);
                if (hasSrc) nd = Math.Min(nd, MaxDur(it));
                it["dur"] = R(nd);
                DropKeysAfter(it, nd);
            }
            else throw new ArgumentException("'edge' must be start or end");
            Touch(c, it);
            c.Label ??= "Trim";
        }
        // speed before the item start = the speed at its start (ramps are item-local)
        private static double SourceOffsetBack(JObject it, double t) => t * SpeedAt(it, 0);
        private static double SourceToTimeBack(JObject it, double src) => src / SpeedAt(it, 0);

        private static readonly string[] KfProps = { "box", "crop", "opacity" };
        private static void ShiftKeys(JObject it, double by)
        {
            if (Math.Abs(by) < 1e-9) return;
            if (it["kf"] is JObject kf)
                foreach (var prop in KfProps)
                    if (kf[prop] is JArray arr)
                    {
                        foreach (var k in arr.OfType<JObject>()) k["t"] = R(D(k["t"], 0) + by);
                        foreach (var k in arr.OfType<JObject>().Where(k => D(k["t"], 0) < -1e-6).ToList()) k.Remove();
                    }
            if (it["ramp"] is JArray ramp)
            {
                foreach (var k in ramp.OfType<JObject>()) k["t"] = R(D(k["t"], 0) + by);
                foreach (var k in ramp.OfType<JObject>().Where(k => D(k["t"], 0) < -1e-6).ToList()) k.Remove();
            }
            if (it["words"] is JArray words)
                foreach (var w in words.OfType<JObject>()) w["t"] = R(D(w["t"], 0) + by);
        }
        private static void DropKeysAfter(JObject it, double dur)
        {
            if (it["kf"] is JObject kf)
                foreach (var prop in KfProps)
                    if (kf[prop] is JArray arr) foreach (var k in arr.OfType<JObject>().Where(k => D(k["t"], 0) > dur + 1e-6).ToList()) k.Remove();
            if (it["ramp"] is JArray ramp) foreach (var k in ramp.OfType<JObject>().Where(k => D(k["t"], 0) > dur + 1e-6).ToList()) k.Remove();
        }

        private static void SplitItem(EditorProjectStore.OpCtx c, JObject op)
        {
            var (it, owner, _) = Find(c, (string?)op["id"]);
            double t = Need(op, "t");
            double start = D(it["start"], 0), dur = D(it["dur"], 1);
            double local = t - start;
            if (local <= MinDur || local >= dur - MinDur) throw new ArgumentException("the split point must be inside the item");
            var right = (JObject)it.DeepClone();
            string newId = FreshId(c, ((string?)it["id"] ?? "i").Substring(0, 1));
            right["id"] = newId;
            right["start"] = R(t);
            right["dur"] = R(dur - local);
            string k = Kind(it);
            if (k == "video" || k == "audio") right["in"] = R(D(it["in"], 0) + SourceOffset(it, local));
            right.Remove("trans");
            right["fadeIn"] = 0;
            ShiftKeys(right, -local);
            it["dur"] = R(local);
            it["fadeOut"] = 0;
            DropKeysAfter(it, local);
            if (it["words"] is JArray words)
            {   // a caption cue: words go with the half they are in
                var lw = new JArray(); var rw = new JArray();
                foreach (var w in words.OfType<JObject>()) (D(w["t"], 0) < local ? lw : rw).Add(w.DeepClone());
                it["words"] = lw;
                foreach (var w in rw.OfType<JObject>()) w["t"] = R(D(w["t"], 0) - local);
                right["words"] = rw;
                if (lw.Count > 0) it["text"] = string.Join(" ", lw.Select(w => (string?)w["w"]));
                if (rw.Count > 0) right["text"] = string.Join(" ", rw.Select(w => (string?)w["w"]));
            }
            owner.Insert(owner.IndexOf(it) + 1, right);
            Touch(c, it); c.Changed.Add(newId); c.Created.Add(newId);
            c.Label ??= "Split";
        }

        private static void DeleteItems(EditorProjectStore.OpCtx c, JObject op)
        {
            var ids = (op["ids"] as JArray)?.Select(x => (string?)x).ToList() ?? new List<string?> { (string?)op["id"] };
            if (ids.Count == 0) throw new ArgumentException("'ids' is empty");
            foreach (var id in ids) { var (it, _, _) = Find(c, id); Touch(c, it); it.Remove(); }
            if (op["ripple"]?.Type == JTokenType.Boolean && (bool)op["ripple"]!) { /* reserved: ripple delete */ }
            c.Label ??= ids.Count == 1 ? "Delete" : "Delete " + ids.Count + " items";
        }

        private static void DuplicateItems(EditorProjectStore.OpCtx c, JObject op)
        {
            var ids = (op["ids"] as JArray)?.Select(x => (string?)x).ToList() ?? new List<string?> { (string?)op["id"] };
            var found = ids.Select(id => Find(c, id)).ToList();
            double groupEnd = found.Max(f => D(f.item["start"], 0) + D(f.item["dur"], 0));
            double groupStart = found.Min(f => D(f.item["start"], 0));
            double offset = op["offset"] != null ? D(op["offset"], 0) : groupEnd - groupStart;
            foreach (var (it, owner, _) in found)
            {
                var copy = (JObject)it.DeepClone();
                string nid = FreshId(c, ((string?)it["id"] ?? "i").Substring(0, 1));
                copy["id"] = nid;
                copy["start"] = R(Math.Max(0, D(it["start"], 0) + offset));
                if (op["track"] != null && owner == Items(c)) copy["track"] = (string)Track(c, (string?)op["track"])["id"]!;
                owner.Add(copy);
                c.Created.Add(nid); c.Changed.Add(nid);
            }
            c.Label ??= "Duplicate";
        }

        private static void SetTransition(EditorProjectStore.OpCtx c, JObject op)
        {
            var (it, _, cap) = Find(c, (string?)op["id"]);
            if (cap != null || !IsVisual(it)) throw new ArgumentException("transitions go on video, photo or text items");
            string? type = (string?)op["type"];
            if (string.IsNullOrEmpty(type) || type == "none")
            {
                var old = it["trans"] as JObject;
                if (old != null && op["keepPosition"]?.Type != JTokenType.Boolean)
                {
                    // the item was pulled left to overlap the previous one: put it back on the cut
                    var prevA = Prev(c, it);
                    if (prevA != null && D(old["dur"], 0) > 0 && Math.Abs(D(it["start"], 0) - (D(prevA["start"], 0) + D(prevA["dur"], 0) - D(old["dur"], 0))) < 0.002)
                        it["start"] = R(D(prevA["start"], 0) + D(prevA["dur"], 0));
                }
                it.Remove("trans");
                Touch(c, it); c.Label ??= "Remove transition";
                return;
            }
            if (!TransitionTypes.Contains(type)) throw new ArgumentException("unknown transition '" + type + "' (one of: " + string.Join(", ", TransitionTypes) + ")");
            double dur = Math.Clamp(D(op["dur"], 0.5), 0.05, 10);
            var prev = Prev(c, it);
            double s = D(it["start"], 0);
            if (prev != null)
            {
                double pEnd = D(prev["start"], 0) + D(prev["dur"], 0);
                // B already overlaps / touches A: make the overlap exactly `dur` by pulling B left (once, from the cut)
                double oldDur = D((it["trans"] as JObject)?["dur"], 0);
                double cut = Math.Abs(s - (pEnd - oldDur)) < 0.01 ? pEnd : s;
                bool onCut = cut - pEnd < 0.01 && cut - pEnd > -dur - 0.01;
                if (onCut)
                {
                    dur = Math.Min(dur, Math.Min(D(prev["dur"], 0), D(it["dur"], 0)) - 1.0 / 240);
                    if (dur < 0.05) throw new ArgumentException("the clips are too short for a transition");
                    it["start"] = R(Math.Max(0, pEnd - dur));
                }
                else dur = Math.Min(dur, D(it["dur"], 0));
            }
            else dur = Math.Min(dur, D(it["dur"], 0));
            it["trans"] = new JObject { ["type"] = type, ["dur"] = R(dur) };
            Touch(c, it);
            c.Label ??= "Transition";
        }

        /// <summary>The item on the same track that ends closest to (and not after the end of) this item's start region.</summary>
        private static JObject? Prev(EditorProjectStore.OpCtx c, JObject it)
        {
            double s = D(it["start"], 0);
            double tr = D((it["trans"] as JObject)?["dur"], 0);
            JObject? best = null; double bestEnd = double.NegativeInfinity;
            foreach (var o in Items(c).OfType<JObject>())
            {
                if (o == it || (string?)o["track"] != (string?)it["track"] || !IsVisual(o)) continue;
                double os = D(o["start"], 0), oe = os + D(o["dur"], 0);
                if (os >= s) continue;
                if (oe > s + Math.Max(tr, 0) + 0.02) continue;   // still running past B's head: not B's predecessor
                if (oe > bestEnd) { best = o; bestEnd = oe; }
            }
            return best;
        }

        private static void Layout(EditorProjectStore.OpCtx c, JObject op)
        {
            var ids = (op["ids"] as JArray)?.Select(x => (string?)x).ToList() ?? new List<string?> { (string?)op["id"] };
            string preset = ((string?)op["preset"] ?? "").ToLowerInvariant();
            if (!LayoutPresets.Contains(preset)) throw new ArgumentException("unknown layout '" + preset + "' (one of: " + string.Join(", ", LayoutPresets) + ")");
            var items = ids.Select(id => Find(c, id).item).Where(IsVisual).ToList();
            if (items.Count == 0) throw new ArgumentException("no visual items to lay out");
            string? variant = (string?)op["variant"];
            const double pip = 0.3, m = 0.03;
            for (int n = 0; n < items.Count; n++)
            {
                var it = items[n];
                (double x, double y, double w, double h, string fit) r = preset switch
                {
                    "full" => (0, 0, 1, 1, "contain"),
                    "center" => (0.2, 0.2, 0.6, 0.6, "contain"),
                    "left" => (0, 0, 0.5, 1, "cover"),
                    "right" => (0.5, 0, 0.5, 1, "cover"),
                    "top" => (0, 0, 1, 0.5, "cover"),
                    "bottom" => (0, 0.5, 1, 0.5, "cover"),
                    "side" => (n % 2 == 0 ? 0 : 0.5, 0, 0.5, 1, "cover"),
                    "stack" => (0, n % 2 == 0 ? 0 : 0.5, 1, 0.5, "cover"),
                    "grid" => ((n % 2) * 0.5, ((n / 2) % 2) * 0.5, 0.5, 0.5, "cover"),
                    "pip-tl" => (m, m, pip, pip, "contain"),
                    "pip-tr" => (1 - m - pip, m, pip, pip, "contain"),
                    "pip-bl" => (m, 1 - m - pip, pip, pip, "contain"),
                    _ => (1 - m - pip, 1 - m - pip, pip, pip, "contain"),
                };
                if (Kind(it) == "text") r.fit = "fill";
                if (string.IsNullOrEmpty(variant) || variant == "main")
                {
                    it["box"] = Rect(r.x, r.y, r.w, r.h);
                    if (Kind(it) != "text") it["fit"] = r.fit;
                    if (it["kf"] is JObject kf) kf.Remove("box");
                }
                else
                {
                    var vs = Child(it, "variants");
                    var v = Child(vs, variant!);
                    v["box"] = Rect(r.x, r.y, r.w, r.h);
                }
                Touch(c, it);
            }
            c.Label ??= "Layout";
        }

        private static void SetCanvas(EditorProjectStore.OpCtx c, JObject op)
        {
            var cv = Canvas(c);
            var set = op["set"] as JObject ?? op;
            string? preset = (string?)set["preset"];
            if (!string.IsNullOrEmpty(preset))
            {
                var p = EditorProjectStore.CanvasPresets.FirstOrDefault(x => x.name == preset);
                if (p.name == null) throw new ArgumentException("unknown canvas preset '" + preset + "' (21:9, 16:9, 4:3, 9:16, 1:1)");
                int h = set["h"] != null ? (int)D(set["h"], p.h) : p.h;
                int w = set["w"] != null ? (int)D(set["w"], p.w) : (preset == "21:9" ? (h == 1080 ? 2560 : h == 1440 ? 3440 : (int)Math.Round(h * 21.0 / 9)) : (int)Math.Round(h * (double)p.w / p.h));
                cv["preset"] = preset; cv["w"] = w & ~1; cv["h"] = h & ~1;
            }
            else
            {
                if (set["w"] != null) { cv["w"] = Math.Clamp((int)D(set["w"], 1920), 16, 8192) & ~1; cv["preset"] = "custom"; }
                if (set["h"] != null) { cv["h"] = Math.Clamp((int)D(set["h"], 1080), 16, 8192) & ~1; cv["preset"] = "custom"; }
            }
            if (set["fps"] != null) cv["fps"] = Math.Clamp(D(set["fps"], 60), 1, 240);
            if (set["bg"] != null) cv["bg"] = (string?)set["bg"];
            c.Changed.Add("canvas");
            c.Label ??= "Canvas";
        }

        private static void SetProject(EditorProjectStore.OpCtx c, JObject op)
        {
            if (op["set"] is not JObject set) throw new ArgumentException("'set' must be an object");
            set = (JObject)set.DeepClone();
            foreach (var k in new[] { "id", "version", "items", "tracks", "created", "modified", "canvas" }) set.Remove(k);
            Merge(c.P, set);
            c.Changed.Add("project");
            c.Label ??= set["name"] != null && set.Count == 1 ? "Rename project" : "Project settings";
        }

        // ───────────────────────────── markers ─────────────────────────────

        private static JArray Markers(EditorProjectStore.OpCtx c) => c.P["markers"] as JArray ?? (JArray)(c.P["markers"] = new JArray());

        private static void AddMarker(EditorProjectStore.OpCtx c, JObject op)
        {
            var m = new JObject
            {
                ["id"] = (string?)op["markerId"] ?? FreshId(c, "k"),
                ["t"] = R(Math.Max(0, Need(op, "t"))),
                ["label"] = (string?)op["label"] ?? "",
                ["color"] = (string?)op["color"] ?? "#ffb030",
            };
            Markers(c).Add(m);
            c.Created.Add((string)m["id"]!); c.Changed.Add("markers");
            c.Label ??= "Add marker";
        }
        private static JObject Marker(EditorProjectStore.OpCtx c, string? id)
            => Markers(c).OfType<JObject>().FirstOrDefault(m => (string?)m["id"] == id) ?? throw new ArgumentException("no marker '" + id + "'");
        private static void UpdateMarker(EditorProjectStore.OpCtx c, JObject op)
        {
            var m = Marker(c, (string?)op["id"]);
            if (op["set"] is not JObject set) throw new ArgumentException("'set' must be an object");
            set = (JObject)set.DeepClone(); set.Remove("id");
            Merge(m, set);
            if (m["t"] != null) m["t"] = R(Math.Max(0, D(m["t"], 0)));
            c.Changed.Add("markers"); c.Label ??= "Edit marker";
        }
        private static void DeleteMarker(EditorProjectStore.OpCtx c, JObject op)
        {
            Marker(c, (string?)op["id"]).Remove();
            c.Changed.Add("markers"); c.Label ??= "Delete marker";
        }

        // ───────────────────────────── keyframes ─────────────────────────────

        private static void SetKeyframe(EditorProjectStore.OpCtx c, JObject op)
        {
            var (it, _, cap) = Find(c, (string?)op["id"]);
            if (cap != null || !IsVisual(it)) throw new ArgumentException("keyframes go on video, photo or text items");
            string prop = ((string?)op["prop"] ?? "").ToLowerInvariant();
            if (!KfProps.Contains(prop)) throw new ArgumentException("'prop' must be box, crop or opacity");
            double t = R(Math.Clamp(Need(op, "t"), 0, D(it["dur"], 0)));
            string ease = (string?)op["ease"] ?? "inout";
            if (ease is not ("linear" or "in" or "out" or "inout" or "hold")) throw new ArgumentException("'ease' must be linear, in, out, inout or hold");
            var kf = Child(it, "kf");
            var arr = kf[prop] as JArray; if (arr == null) { arr = new JArray(); kf[prop] = arr; }
            JObject key;
            if (prop == "opacity")
            {
                double v = op["value"] is JObject vo ? D(vo["v"], 1) : D(op["value"], double.NaN);
                if (double.IsNaN(v)) v = D(it["opacity"], 1);
                key = new JObject { ["t"] = t, ["v"] = Math.Clamp(v, 0, 1), ["ease"] = ease };
            }
            else
            {
                var r = op["value"] as JObject ?? (it[prop] as JObject) ?? Rect(0, 0, 1, 1);
                key = new JObject { ["t"] = t, ["x"] = R(D(r["x"], 0)), ["y"] = R(D(r["y"], 0)), ["w"] = R(D(r["w"], 1)), ["h"] = R(D(r["h"], 1)), ["ease"] = ease };
            }
            foreach (var old in arr.OfType<JObject>().Where(k => Math.Abs(D(k["t"], 0) - t) < 0.0005).ToList()) old.Remove();
            int at = 0; while (at < arr.Count && D(arr[at]["t"], 0) < t) at++;
            arr.Insert(at, key);
            Touch(c, it); c.Label ??= "Keyframe";
        }
        private static void DeleteKeyframe(EditorProjectStore.OpCtx c, JObject op)
        {
            var (it, _, _) = Find(c, (string?)op["id"]);
            string prop = ((string?)op["prop"] ?? "").ToLowerInvariant();
            if (it["kf"] is not JObject kf || kf[prop] is not JArray arr) throw new ArgumentException("no " + prop + " keyframes");
            if (op["t"] == null) arr.RemoveAll();
            else
            {
                double t = Need(op, "t");
                var hit = arr.OfType<JObject>().Where(k => Math.Abs(D(k["t"], 0) - t) < 0.01).ToList();
                if (hit.Count == 0) throw new ArgumentException("no " + prop + " keyframe at " + t.ToString("0.###", Inv));
                foreach (var k in hit) k.Remove();
            }
            if (arr.Count == 0) kf.Remove(prop);
            if (!kf.HasValues) it.Remove("kf");
            Touch(c, it); c.Label ??= "Delete keyframe";
        }

        // ───────────────────────────── phone layout ─────────────────────────────

        /// <summary>One clip → a 9:16 phone layout: top half = one crop, bottom half = another crop of the same clip
        /// (a muted copy on a new track that only the phone version shows).</summary>
        private static void PhoneLayout(EditorProjectStore.OpCtx c, JObject op)
        {
            var (it, _, cap) = Find(c, (string?)op["id"]);
            if (cap != null || Kind(it) != "video") throw new ArgumentException("the phone layout works on a video clip");
            EnsurePhoneVariant(c);
            var phone = PhoneCanvas(c);
            double srcW = D(it["srcW"], 0), srcH = D(it["srcH"], 0);
            if (srcW <= 0 || srcH <= 0) { srcW = 3440; srcH = 1440; }
            double split = Math.Clamp(D(op["split"], 0.5), 0.2, 0.8);
            // crop aspect = the half-box aspect in pixels, so "contain" fills the half exactly
            JObject CropFor(JObject? want, double boxH, double defCx)
            {
                double boxAspect = phone.w / (phone.h * boxH);
                double h = 1, w = boxAspect * srcH / srcW;
                if (w > 1) { w = 1; h = srcW / (boxAspect * srcH); }
                if (want != null && want["w"] != null)
                {
                    // keep the caller's size/position but force the aspect from its width
                    w = Math.Clamp(D(want["w"], w), 0.02, 1); h = Math.Clamp(w * srcW / (boxAspect * srcH), 0.02, 1);
                    if (h >= 1) { h = 1; w = boxAspect * srcH / srcW; }
                    return Rect(Math.Clamp(D(want["x"], 0), 0, 1 - w), Math.Clamp(D(want["y"], 0), 0, 1 - h), w, h);
                }
                return Rect(Math.Clamp(defCx - w / 2, 0, 1 - w), Math.Clamp(0.5 - h / 2, 0, 1 - h), w, h);
            }
            var topCrop = CropFor(op["top"] as JObject ?? (op["top"] as JObject)?["crop"] as JObject, split, 0.5);
            var botCrop = CropFor(op["bottom"] as JObject, 1 - split, 0.25);

            var vs = Child(it, "variants");
            vs["phone"] = new JObject { ["box"] = Rect(0, 0, 1, split), ["crop"] = topCrop };
            it["fit"] = it["fit"] ?? "contain";
            Touch(c, it);

            // the bottom copy: an existing one (same pairing id) is reused, else a new track above
            string pairId = (string?)it["id"] ?? throw new ArgumentException("the clip has no id");
            var copy = Items(c).OfType<JObject>().FirstOrDefault(o => (string?)o["phonePair"] == pairId);
            if (copy == null)
            {
                var add = new JObject { ["op"] = "add_track", ["track"] = new JObject { ["kind"] = "video", ["name"] = "Phone bottom" } };
                int before = c.Created.Count;
                AddTrack(c, add);
                string trackId = c.Created[^1];
                c.Created.RemoveRange(before, c.Created.Count - before);
                copy = (JObject)it.DeepClone();
                copy["id"] = FreshId(c, "i");
                copy["track"] = trackId;
                copy["phonePair"] = pairId;
                copy.Remove("trans");
                copy["audio"] = new JObject
                {
                    ["game"] = new JObject { ["on"] = false, ["vol"] = 1 },
                    ["mic"] = new JObject { ["on"] = false, ["vol"] = 1 },
                    ["chat"] = new JObject { ["on"] = false, ["vol"] = 1 },
                };
                Items(c).Add(copy);
                c.Created.Add((string)copy["id"]!);
            }
            else
            {
                foreach (var k in new[] { "start", "dur", "in", "speed", "ramp", "src", "srcDur" })
                    if (it[k] != null) copy[k] = it[k]!.DeepClone(); else copy.Remove(k);
            }
            copy["variants"] = new JObject
            {
                ["main"] = new JObject { ["hidden"] = true },
                ["phone"] = new JObject { ["box"] = Rect(0, split, 1, 1 - split), ["crop"] = botCrop },
            };
            Touch(c, copy);
            c.Label ??= "Phone layout";
        }

        public static void EnsurePhoneVariant(EditorProjectStore.OpCtx c)
        {
            var output = c.P["output"] as JObject ?? (JObject)(c.P["output"] = new JObject());
            var vars = output["variants"] as JArray ?? (JArray)(output["variants"] = new JArray());
            if (!vars.OfType<JObject>().Any(v => (string?)v["name"] == "phone"))
                vars.Add(new JObject { ["name"] = "phone", ["canvas"] = new JObject { ["w"] = 1080, ["h"] = 1920 } });
        }
        private static (double w, double h) PhoneCanvas(EditorProjectStore.OpCtx c)
        {
            var v = (c.P["output"]?["variants"] as JArray)?.OfType<JObject>().FirstOrDefault(x => (string?)x["name"] == "phone");
            return (D(v?["canvas"]?["w"], 1080), D(v?["canvas"]?["h"], 1920));
        }

        // ───────────────────────────── captions ─────────────────────────────

        private static JObject CaptionTrack(EditorProjectStore.OpCtx c, string? id, bool create)
        {
            var t = Tracks(c).OfType<JObject>().FirstOrDefault(x => TrackKind(x) == "captions" && (id == null || (string?)x["id"] == id));
            if (t != null) return t;
            if (!create) throw new ArgumentException("no captions track" + (id != null ? " '" + id + "'" : ""));
            int before = c.Created.Count;
            AddTrack(c, new JObject { ["track"] = new JObject { ["kind"] = "captions", ["name"] = "Captions" } });
            string newId = c.Created[^1];
            c.Created.RemoveRange(before, c.Created.Count - before);
            c.Created.Add(newId);
            return Track(c, newId);
        }

        private static void AddCaption(EditorProjectStore.OpCtx c, JObject op)
            => AddCaptionObj(c, op["item"] as JObject ?? op, (string?)op["track"]);

        private static void AddCaptionObj(EditorProjectStore.OpCtx c, JObject src, string? trackId)
        {
            var t = CaptionTrack(c, trackId, true);
            var arr = t["items"] as JArray ?? (JArray)(t["items"] = new JArray());
            var cue = new JObject
            {
                ["id"] = FreshId(c, "c"),
                ["start"] = R(Math.Max(0, D(src["start"], 0))),
                ["dur"] = R(Math.Max(0.05, D(src["dur"], 2))),
                ["text"] = (string?)src["text"] ?? "",
            };
            if (src["words"] is JArray w) cue["words"] = w.DeepClone();
            int at = 0; while (at < arr.Count && D(arr[at]["start"], 0) <= D(cue["start"], 0)) at++;
            arr.Insert(at, cue);
            c.Created.Add((string)cue["id"]!); c.Changed.Add((string)cue["id"]!);
            c.Label ??= "Add caption";
        }

        /// <summary>Replace all cues of a captions track (generated captions land here as ONE undo step).</summary>
        private static void SetCaptions(EditorProjectStore.OpCtx c, JObject op)
        {
            var t = CaptionTrack(c, (string?)op["track"], true);
            var arr = new JArray();
            foreach (var src in (op["items"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var cue = new JObject
                {
                    ["id"] = (string?)src["id"] is string sid && sid.Length > 0 && !IdTaken(c, sid) ? sid : FreshId(c, "c"),
                    ["start"] = R(Math.Max(0, D(src["start"], 0))),
                    ["dur"] = R(Math.Max(0.05, D(src["dur"], 1))),
                    ["text"] = (string?)src["text"] ?? "",
                };
                if (src["words"] is JArray w) cue["words"] = w.DeepClone();
                arr.Add(cue);
                c.Changed.Add((string)cue["id"]!);
            }
            foreach (var old in (t["items"] as JArray ?? new JArray()).OfType<JObject>()) c.Changed.Add((string?)old["id"] ?? "");
            t["items"] = new JArray(arr.OfType<JObject>().OrderBy(x => D(x["start"], 0)));
            if (op["style"] is JObject st) { var s = t["style"] as JObject ?? new JObject(); Merge(s, st); t["style"] = s; }
            c.Changed.Add((string)t["id"]!);
            c.Label ??= "Captions";
        }
    }
}
