// BridgeApi (partial) - keyframe probe for the in-page clip editor. Playback itself is now an HTML5 <video> in the
// WebView (web/app.js) — no native surface. C# only supplies keyframe times so the editor can snap the scrubber +
// bookmarks to real landing points; posted back via window.onClipKeyframes.
using Newtonsoft.Json;

namespace SpartaClips
{
    public partial class BridgeApi
    {
        public void GetClipKeyframes(string name)
        {
            // PathOf (File.Exists against the possibly-SMB clips folder) belongs off-thread too, not just the probe.
            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    var orig = ClipLibrary.PathOf(name); if (orig == null) return;
                    PostKeyframes(name, orig);
                }
                catch { }
            });
        }
        // A clip the <video> element cannot scrub (too few keyframes — e.g. a raw hardware recording with ONE keyframe:
        // every seek fell back to 0:00 and the playhead stuck at the start) is played from its 720p scrub proxy instead
        // (a keyframe every 20 frames). Cached → instant; otherwise built now. Posts the proxy URL + ITS keyframes, or
        // "" when it could not be built. The original file stays the source for every trim / export.
        public void EnsureScrubProxy(string name)
        {
            System.Threading.Tasks.Task.Run(async () =>
            {
                string url = ""; double[] kf = System.Array.Empty<double>();
                try
                {
                    var orig = ClipLibrary.PathOf(name);
                    if (orig != null)
                    {
                        string? proxy = await ClipFfmpeg.EnsureProxyAsync(orig);
                        if (proxy != null)
                        {
                            url = "https://clipproxy.local/" + System.Uri.EscapeDataString(System.IO.Path.GetFileName(proxy));
                            kf = await ClipFfmpeg.KeyframesAsync(proxy);
                        }
                    }
                }
                catch { }
                try { PostToWeb("window.onClipScrubProxy && window.onClipScrubProxy(" + JsonConvert.SerializeObject(name) + "," + JsonConvert.SerializeObject(url) + "," + JsonConvert.SerializeObject(kf) + ")"); } catch { }
            });
        }
        private void PostKeyframes(string name, string path)
        {
            System.Threading.Tasks.Task.Run(async () =>
            {
                var kf = await ClipFfmpeg.KeyframesAsync(path);
                try { PostToWeb("window.onClipKeyframes && window.onClipKeyframes(" + JsonConvert.SerializeObject(name) + "," + JsonConvert.SerializeObject(kf) + ")"); } catch { }
            });
        }

        // Fractional rect {lf,tf,wf,hf} of the WebView client — still used by the drag-to-Discord proxy (BridgeApi.Share).
        private sealed class RectDto { public double lf { get; set; } public double tf { get; set; } public double wf { get; set; } public double hf { get; set; } }
    }
}
