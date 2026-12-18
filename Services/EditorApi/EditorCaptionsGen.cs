// "Generate captions" for a clip on the timeline: picks the clip's sound (mic, else chat, else the game sound, or the
// one the user chose), runs EditorTranscriber on exactly the part of the source the item uses, maps the recognised
// words from source time to timeline time (speed and ramps included) and writes them to a captions track through the
// store as ONE undoable step (so the window, the control API and undo all see it). Cues of other clips on that track
// stay; cues under this item are replaced.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    internal static class EditorCaptionsGen
    {
        /// <summary>Progress for the open window: (itemId, phase "download" | "listen", 0..1).</summary>
        public static Action<string, string, double>? ProgressSink;
        /// <summary>The finished result (same JSON the API returns) for the open window.</summary>
        public static Action<JObject>? DoneSink;

        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
        private static CancellationTokenSource? _running;
        public static bool Busy => _running != null;

        /// <summary>Settings > Automatic captions. The window pushes the user's choice (EditorSetAutoCaptions); before
        /// that (tray only, or the window not loaded yet) the saved setting counts. While off nothing downloads.</summary>
        public static bool? EnabledOverride;
        public static bool Enabled => EnabledOverride ?? AppConfig.AutoCaptions();
        public const string OffError = "Automatic captions are off in Settings";

        /// <summary>Cancel a running generation (false = none running).</summary>
        public static bool Cancel() { var c = _running; if (c == null) return false; try { c.Cancel(); } catch { } return true; }

        /// <summary>The sound file to listen to: "mic" | "chat" | "game" | "auto" (mic, chat, then the game sound).</summary>
        public static (string kind, string path)? SourceFor(JObject item, string? want)
        {
            want = (want ?? "auto").Trim().ToLowerInvariant();
            string? Side(string k)
            {
                var s = item["audio"]?[k] as JObject;
                string? p = (string?)s?["path"];
                return !string.IsNullOrEmpty(p) && System.IO.File.Exists(p) ? p : null;
            }
            string? game = (string?)item["src"];
            if (want == "mic") return Side("mic") is string m ? ("mic", m) : null;
            if (want == "chat") return Side("chat") is string c ? ("chat", c) : null;
            if (want == "game") return !string.IsNullOrEmpty(game) && System.IO.File.Exists(game) ? ("game", game!) : null;
            bool On(string k) => (bool?)item["audio"]?[k]?["on"] != false;
            if (Side("mic") is string m2 && On("mic")) return ("mic", m2);
            if (Side("chat") is string c2 && On("chat")) return ("chat", c2);
            if (!string.IsNullOrEmpty(game) && System.IO.File.Exists(game)) return ("game", game!);
            return null;
        }

        /// <summary>Generate captions for a video item (null / "" = the first video on the timeline). origin = "ui" | "api"
        /// (who the undo step and the broadcast name). Returns {ok, track, count, words, source, language, backend, seconds}
        /// or {ok:false, error}.</summary>
        public static async Task<JObject> GenerateAsync(string? itemId, string? source, string origin, CancellationToken ct)
        {
            string id = itemId ?? "";
            if (!Enabled) return Fail(OffError);   // never download or listen while the user has it off
            if (!await Gate.WaitAsync(0, ct)) return Fail("captions are already being generated");
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _running = cts;
            try
            {
                var proj = EditorProjectStore.Current;
                var item = (proj["items"] as JArray ?? new JArray()).OfType<JObject>()
                    .Where(i => ((string?)i["type"] ?? "video") == "video")
                    .FirstOrDefault(i => string.IsNullOrEmpty(itemId) || (string?)i["id"] == itemId);
                if (item == null) return Fail(string.IsNullOrEmpty(itemId) ? "there is no clip on the timeline" : "no clip '" + itemId + "' on the timeline");
                item = (JObject)item.DeepClone();
                id = (string?)item["id"] ?? "";
                var src = SourceFor(item, source);
                if (src == null) return Fail(source is "mic" or "chat" ? "this clip has no " + source + " recording" : "this clip has no sound to listen to");

                // first use: download whisper + the speech model (shown as its own phase)
                if (!EditorTranscriber.Ready)
                {
                    ProgressSink?.Invoke(id, "download", 0);
                    var dp = new Throttled(v => ProgressSink?.Invoke(id, "download", v));
                    if (!await EditorTranscriber.EnsureAsync(dp, cts.Token)) return Fail("the speech recognition could not be downloaded (see the log)");
                }
                ProgressSink?.Invoke(id, "listen", 0);
                double start = D(item["start"], 0), dur = D(item["dur"], 0), inP = D(item["in"], 0);
                double srcEnd = inP + EditorOps.SourceOffset(item, dur);
                var lp = new Throttled(v => ProgressSink?.Invoke(id, "listen", v));
                var res = await EditorTranscriber.TranscribeAsync(src.Value.path, inP, srcEnd, null, lp, cts.Token);

                // source seconds -> timeline seconds (inverse of the item's speed curve)
                var map = new SourceMap(item);
                var cues = new JArray();
                foreach (var c in res.Items)
                {
                    double a = map.Timeline(c.Start), b = map.Timeline(c.Start + c.Dur);
                    if (b <= start + 1e-3 || a >= start + dur - 1e-3) continue;
                    a = Math.Max(start, a); b = Math.Min(start + dur, Math.Max(b, a + 0.05));
                    var words = new JArray(c.Words.Select(w =>
                    {
                        double wa = map.Timeline(c.Start + w.T), wb = map.Timeline(c.Start + w.T + w.D);
                        return new JObject { ["t"] = R(Math.Max(0, wa - a)), ["d"] = R(Math.Max(0.01, wb - wa)), ["w"] = w.W };
                    }));
                    cues.Add(new JObject { ["start"] = R(a), ["dur"] = R(b - a), ["text"] = c.Text, ["words"] = words });
                }

                // the captions track: the first one (made when missing); cues of other clips stay
                var cur = EditorProjectStore.Current;
                var track = (cur["tracks"] as JArray ?? new JArray()).OfType<JObject>().FirstOrDefault(t => (string?)t["kind"] == "captions");
                var keep = (track?["items"] as JArray ?? new JArray()).OfType<JObject>()
                    .Where(q => D(q["start"], 0) + D(q["dur"], 0) <= start + 1e-3 || D(q["start"], 0) >= start + dur - 1e-3)
                    .Select(q => (JObject)q.DeepClone());
                var all = new JArray(keep.Concat(cues.OfType<JObject>()).OrderBy(q => D(q["start"], 0)));
                var op = new JObject { ["op"] = "set_captions", ["items"] = all };
                if (track != null) op["track"] = (string?)track["id"];
                var ar = EditorProjectStore.Apply(new JArray(op), origin, "Generate captions");
                if (!ar.Ok) return Fail(ar.Error ?? "the captions could not be added");
                var after = (EditorProjectStore.Current["tracks"] as JArray ?? new JArray()).OfType<JObject>().FirstOrDefault(t => (string?)t["kind"] == "captions");
                var r = new JObject
                {
                    ["ok"] = true, ["item"] = id, ["track"] = (string?)after?["id"], ["count"] = cues.Count,
                    ["words"] = cues.OfType<JObject>().Sum(q => (q["words"] as JArray)?.Count ?? 0),
                    ["text"] = string.Join(" ", cues.OfType<JObject>().Select(q => (string?)q["text"])),
                    ["cues"] = cues, ["style"] = after?["style"]?.DeepClone(),
                    ["source"] = src.Value.kind, ["language"] = res.Language, ["backend"] = res.Backend, ["seconds"] = Math.Round(res.Seconds, 1),
                };
                DoneSink?.Invoke(r);
                return r;
            }
            catch (OperationCanceledException) { return Fail("cancelled", id); }
            catch (Exception ex) { DiagLog.Line("EDITOR", "captions failed: " + ex); return Fail(ex.Message, id); }
            finally { _running = null; cts.Dispose(); Gate.Release(); }

            JObject Fail(string why, string? it = null)
            {
                var f = new JObject { ["ok"] = false, ["error"] = why, ["item"] = it ?? id };
                DoneSink?.Invoke(f);
                return f;
            }
        }

        /// <summary>Source time -> timeline time for one item (speed, ramp), by inverting SourceOffset on a fine table.</summary>
        private sealed class SourceMap
        {
            private readonly double _start, _in, _dur;
            private readonly double[] _t, _s;
            public SourceMap(JObject it)
            {
                _start = D(it["start"], 0); _in = D(it["in"], 0); _dur = Math.Max(1e-3, D(it["dur"], 0));
                int n = Math.Clamp((int)(_dur * 50), 2, 50000);
                _t = new double[n + 1]; _s = new double[n + 1];
                for (int i = 0; i <= n; i++) { _t[i] = _dur * i / n; _s[i] = EditorOps.SourceOffset(it, _t[i]); }
            }
            public double Timeline(double src)
            {
                double s = src - _in;
                if (s <= 0) return _start + (_s[1] > 0 ? s * _t[1] / _s[1] : 0);
                int lo = 0, hi = _s.Length - 1;
                if (s >= _s[hi]) return _start + _dur + (s - _s[hi]);
                while (hi - lo > 1) { int m = (lo + hi) / 2; if (_s[m] <= s) lo = m; else hi = m; }
                double f = _s[hi] > _s[lo] ? (s - _s[lo]) / (_s[hi] - _s[lo]) : 0;
                return _start + _t[lo] + (_t[hi] - _t[lo]) * f;
            }
        }

        private sealed class Throttled : IProgress<double>
        {
            private readonly Action<double> _a; private long _last; private double _lastV = -1;
            public Throttled(Action<double> a) { _a = a; }
            public void Report(double v)
            {
                long now = Environment.TickCount64;
                if (v < 1 && now - _last < 150 && Math.Abs(v - _lastV) < 0.05) return;
                _last = now; _lastV = v; _a(v);
            }
        }

        private static double R(double v) => Math.Round(v, 3);
        private static double D(JToken? t, double def)
        {
            if (t == null || t.Type == JTokenType.Null) return def;
            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float) { double v = t.Value<double>(); return double.IsFinite(v) ? v : def; }
            return double.TryParse(t.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : def;
        }
    }
}
