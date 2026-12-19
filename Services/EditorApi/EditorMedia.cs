// Media facts the editor needs about a file (duration, picture size, frame rate, sound, sidecars), probed once and
// cached by path + size + mtime; and the fill-in step that lets API callers add a clip by its library name.
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    internal static class EditorMedia
    {
        private static readonly ConcurrentDictionary<string, JObject> Cache = new ConcurrentDictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly string[] ImageExt = { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif" };
        private static readonly string[] AudioExt = { ".mp3", ".wav", ".m4a", ".aac", ".flac", ".ogg", ".opus", ".wma" };

        /// <summary>{path, kind: video|image|audio, duration, width, height, fps, hasAudio, codec, mic, chat, clip}.</summary>
        public static async Task<JObject> ProbeAsync(string path)
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) throw new FileNotFoundException("file not found: " + path);
            string key = fi.FullName + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
            if (Cache.TryGetValue(key, out var hit)) return (JObject)hit.DeepClone();
            if (!await ClipFfmpeg.EnsureAsync()) throw new InvalidOperationException("FFmpeg is not available");
            string ff = Av1Transcoder.FfmpegPath!;
            string probe = Path.Combine(Path.GetDirectoryName(ff)!, "ffprobe.exe");
            var psi = new ProcessStartInfo(probe, "-v error -show_entries stream=codec_type,codec_name,width,height,avg_frame_rate,r_frame_rate:stream_disposition=attached_pic:format=duration -of json \"" + fi.FullName + "\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
            string json;
            using (var p = Process.Start(psi) ?? throw new InvalidOperationException("ffprobe did not start"))
            {
                try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
                await p.WaitForExitAsync();
                json = await o; await e;
            }
            var jo = JObject.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            string ext = fi.Extension.ToLowerInvariant();
            var r = new JObject { ["path"] = fi.FullName, ["duration"] = 0, ["width"] = 0, ["height"] = 0, ["fps"] = 0, ["hasAudio"] = false, ["codec"] = "" };
            bool hasVideo = false;
            foreach (var s in (jo["streams"] as JArray ?? new JArray()).OfType<JObject>())
            {
                string type = (string?)s["codec_type"] ?? "";
                if (type == "audio") r["hasAudio"] = true;
                else if (type == "video" && !hasVideo && (int?)s["disposition"]?["attached_pic"] != 1)
                {
                    hasVideo = true;
                    r["width"] = (int?)s["width"] ?? 0; r["height"] = (int?)s["height"] ?? 0; r["codec"] = (string?)s["codec_name"] ?? "";
                    double fps = Ratio((string?)s["avg_frame_rate"]); if (fps <= 0 || fps > 1000) fps = Ratio((string?)s["r_frame_rate"]);
                    r["fps"] = Math.Round(fps, 3);
                }
            }
            double dur = 0; double.TryParse((string?)jo["format"]?["duration"] ?? "0", NumberStyles.Float, Inv, out dur);
            r["duration"] = Math.Round(dur, 6);
            string kind = ImageExt.Contains(ext) || (hasVideo && dur <= 0.05 && !AudioExt.Contains(ext)) ? "image" : hasVideo ? "video" : "audio";
            r["kind"] = kind;
            if (kind == "video")
            {
                string mic = ClipRecorder.MicSidecar(fi.FullName), chat = ClipRecorder.ChatSidecar(fi.FullName);
                r["mic"] = File.Exists(mic) ? mic : "";
                r["chat"] = File.Exists(chat) ? chat : "";
                string dir = Path.GetFullPath(Path.GetDirectoryName(fi.FullName) ?? "").TrimEnd('\\');
                bool inLib = string.Equals(dir, Path.GetFullPath(ClipRecorder.ClipsDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                          || string.Equals(dir, Path.GetFullPath(ClipRecorder.EditedDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
                r["clip"] = inLib ? fi.Name : "";
            }
            Cache[key] = r;
            return (JObject)r.DeepClone();
        }

        private static double Ratio(string? s)
        {
            var f = (s ?? "").Split('/');
            return f.Length == 2 && double.TryParse(f[0], NumberStyles.Float, Inv, out var a) && double.TryParse(f[1], NumberStyles.Float, Inv, out var b) && b > 0 ? a / b : 0;
        }

        /// <summary>Before an API batch: add_item may name a library clip ("clip": "Game_….mp4") or a bare path; fill in
        /// src, type, source length / size / rate, a default name and the clip's mic / chat sidecars.</summary>
        public static async Task FillOpsAsync(JArray ops)
        {
            foreach (var op in ops.OfType<JObject>())
            {
                if (((string?)op["op"] ?? "").ToLowerInvariant() != "add_item" || op["item"] is not JObject it) continue;
                string type = ((string?)it["type"] ?? "").ToLowerInvariant();
                if (type is "text" or "caption" or "shape" or "region") continue;
                string? src = (string?)it["src"];
                string? clip = (string?)it["clip"];
                if (string.IsNullOrWhiteSpace(src) && !string.IsNullOrWhiteSpace(clip))
                {
                    src = ClipLibrary.PathOf(clip!) ?? throw new ArgumentException("no clip named '" + clip + "' (see list_clips)");
                    it["src"] = src;
                }
                if (string.IsNullOrWhiteSpace(src)) continue;
                var info = await ProbeAsync(src!);
                if (type.Length == 0) it["type"] = type = (string)info["kind"]!;
                if (it["name"] == null) it["name"] = Path.GetFileNameWithoutExtension(src);
                if (type == "video" || type == "audio")
                {
                    if (it["srcDur"] == null) it["srcDur"] = info["duration"];
                }
                if (type == "video")
                {
                    if (it["srcW"] == null) it["srcW"] = info["width"];
                    if (it["srcH"] == null) it["srcH"] = info["height"];
                    if (it["srcFps"] == null) it["srcFps"] = info["fps"];
                    if (it["clip"] == null && ((string?)info["clip"] ?? "").Length > 0) it["clip"] = info["clip"];
                    if (it["hasAudio"] == null) it["hasAudio"] = info["hasAudio"];
                }
                if (type == "image")
                {
                    if (it["srcW"] == null) it["srcW"] = info["width"];
                    if (it["srcH"] == null) it["srcH"] = info["height"];
                    _ = EditorAnim.PrepareAsync(src!);   // an animated GIF / WebP: its frames for the export, made now
                }
            }
        }
    }
}
