// MainForm (partial) — https://editormedia.local/: serves the editor any file its project uses that is not a library
// clip (photos, music, outside videos, text pictures, preview renders), with byte ranges so <video> can seek. Only
// files the current project references (or the editor's own temp / asset folders) are served.
using System;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Web.WebView2.Core;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    public partial class MainForm
    {
        private const int MaxRangeChunk = 8 * 1024 * 1024;

        /// <summary>URL for a local file: https://editormedia.local/f/&lt;base64url(path)&gt;/&lt;file name&gt;.</summary>
        public static string EditorMediaUrl(string path)
        {
            if (string.IsNullOrEmpty(path)) return "";
            string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(Path.GetFullPath(path))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return "https://editormedia.local/f/" + b64 + "/" + Uri.EscapeDataString(Path.GetFileName(path));
        }

        private void InitEditorMedia(CoreWebView2 core)
        {
            core.AddWebResourceRequestedFilter("https://editormedia.local/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (s, e) =>
            {
                try
                {
                    var uri = new Uri(e.Request.Uri);
                    if (!uri.Host.Equals("editormedia.local", StringComparison.OrdinalIgnoreCase)) return;
                    var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2 || parts[0] != "f") { e.Response = core.Environment.CreateWebResourceResponse(null, 404, "Not Found", ""); return; }
                    string b64 = parts[1].Replace('-', '+').Replace('_', '/');
                    b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
                    string path = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                    if (!Allowed(path) || !File.Exists(path)) { e.Response = core.Environment.CreateWebResourceResponse(null, 404, "Not Found", "Access-Control-Allow-Origin: *"); return; }

                    var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    long len = fs.Length;
                    string mime = EditorMime(path);
                    string common = "Content-Type: " + mime + "\r\nAccept-Ranges: bytes\r\nAccess-Control-Allow-Origin: *\r\nCache-Control: no-cache";
                    string? range = null;
                    try { if (e.Request.Headers.Contains("Range")) range = e.Request.Headers.GetHeader("Range"); } catch { }
                    if (range != null && range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase) && len > 0)
                    {
                        var r = range.Substring(6).Split(',')[0].Split('-');
                        long a = 0, b = len - 1;
                        if (r[0].Length > 0) long.TryParse(r[0], out a);
                        if (r.Length > 1 && r[1].Length > 0) long.TryParse(r[1], out b);
                        if (r[0].Length == 0 && r.Length > 1 && long.TryParse(r[1], out long suffix)) { a = Math.Max(0, len - suffix); b = len - 1; }
                        a = Math.Clamp(a, 0, len - 1); b = Math.Clamp(b, a, len - 1);
                        b = Math.Min(b, a + MaxRangeChunk - 1);   // answer big open ranges in pieces; the player asks again
                        var buf = new byte[b - a + 1];
                        fs.Position = a; int got = 0;
                        while (got < buf.Length) { int n = fs.Read(buf, got, buf.Length - got); if (n <= 0) break; got += n; }
                        fs.Dispose();
                        e.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(buf, 0, got), 206, "Partial Content",
                            common + "\r\nContent-Range: bytes " + a + "-" + (a + got - 1) + "/" + len + "\r\nContent-Length: " + got);
                        return;
                    }
                    e.Response = core.Environment.CreateWebResourceResponse(fs, 200, "OK", common + "\r\nContent-Length: " + len);
                }
                catch { }
            };
        }

        /// <summary>Only what the editor needs: files the current project references, its asset folder, editor temp renders.</summary>
        private static bool Allowed(string path)
        {
            string full;
            try { full = Path.GetFullPath(path); } catch { return false; }
            bool Under(string dir) { try { return full.StartsWith(Path.GetFullPath(dir).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase); } catch { return false; } }
            if (Under(EditorJobs.TempDir) || Under(EditorProjectStore.ProjectsDir) || Under(ClipRecorder.ClipsDir) || Under(EditorProxy.CacheDir)) return true;
            if (EditorAllowExtra.Contains(full)) return true;
            var p = EditorProjectStore.Current;
            foreach (var it in EditorProjectStore.AllItems(p))
            {
                foreach (var s in new[] { (string?)it["src"], (string?)it["audio"]?["mic"]?["path"], (string?)it["audio"]?["chat"]?["path"] })
                    if (!string.IsNullOrEmpty(s) && string.Equals(SafeFull(s!), full, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
        /// <summary>Files picked in "Add photo / music / video" before they are on the timeline (the bin previews them).</summary>
        internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> EditorAllowSet = new(StringComparer.OrdinalIgnoreCase);
        private static System.Collections.Generic.ICollection<string> EditorAllowExtra => EditorAllowSet.Keys;
        private static string SafeFull(string p) { try { return Path.GetFullPath(p); } catch { return p; } }

        private static string EditorMime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".mp4" or ".m4v" => "video/mp4", ".mov" => "video/quicktime", ".mkv" => "video/x-matroska", ".webm" => "video/webm",
            ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp", ".bmp" => "image/bmp", ".gif" => "image/gif",
            ".mp3" => "audio/mpeg", ".wav" => "audio/wav", ".m4a" or ".aac" => "audio/mp4", ".flac" => "audio/flac", ".ogg" or ".opus" => "audio/ogg",
            _ => "application/octet-stream",
        };
    }
}
