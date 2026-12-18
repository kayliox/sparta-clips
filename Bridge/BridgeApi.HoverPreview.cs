// BridgeApi (partial) — live hover previews (Services/Capture/HoverPreview.cs) for the gallery and the editor bin.
// Everything runs off the UI thread; answers come back through window.onHoverPreview(name, url, state) and
// window.onHoverCache({bytes, count}).
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace SpartaClips
{
    public partial class BridgeApi
    {
        private void EnsureHoverWired()
        {
            HoverPreview.Start();
            HoverPreview.Sink = (name, url, st) =>
                PostToWeb("window.onHoverPreview && window.onHoverPreview(" + JsonConvert.SerializeObject(name) + "," + JsonConvert.SerializeObject(url) + "," + JsonConvert.SerializeObject(st) + ")");
        }

        /// <summary>The mouse is on a card: the preview's URL now, or "building" and the URL once it is built.</summary>
        public void HoverPreviewRequest(string name)
        {
            EnsureHoverWired();
            Task.Run(() => { try { HoverPreview.Request(name ?? ""); } catch { } });
        }

        /// <summary>The cards on screen (JSON array of clip names, page order): they are warmed first.</summary>
        public void HoverPreviewVisible(string namesJson)
        {
            EnsureHoverWired();
            Task.Run(() =>
            {
                try { var arr = JsonConvert.DeserializeObject<string[]>(namesJson ?? "[]"); if (arr != null) HoverPreview.SetVisible(arr); } catch { }
            });
        }

        public void SetHoverPreviews(bool on) { EnsureHoverWired(); HoverPreview.SetEnabled(on); }

        public void HoverCacheInfo()
        {
            Task.Run(() => { var (b, c) = HoverPreview.CacheSize(); PostToWeb("window.onHoverCache && window.onHoverCache(" + JsonConvert.SerializeObject(new { bytes = b, count = c }) + ")"); });
        }

        public void ClearHoverCache()
        {
            Task.Run(() =>
            {
                long freed = 0; try { freed = HoverPreview.Clear(); } catch { }
                var (b, c) = HoverPreview.CacheSize();
                PostToWeb("window.onHoverCache && window.onHoverCache(" + JsonConvert.SerializeObject(new { bytes = b, count = c, freed }) + ")");
            });
        }

#if CDP_HOOK
        // ── Test hooks (deploy.ps1 -TestHooks builds only) ──
        public string HoverTestState() { try { return HoverPreview.StatusJson(); } catch { return "{}"; } }
        /// <summary>{game: true|false|null, recording: true|null} — stand-ins for a game in front / a recording.</summary>
        public void HoverTestForce(string json)
        {
            try
            {
                var o = Newtonsoft.Json.Linq.JObject.Parse(json ?? "{}");
                HoverPreview.TestGame = o["game"]?.Type == Newtonsoft.Json.Linq.JTokenType.Boolean ? (bool?)o["game"] : null;
                HoverPreview.TestRecording = o["recording"]?.Type == Newtonsoft.Json.Linq.JTokenType.Boolean ? (bool?)o["recording"] : null;
            }
            catch { }
        }
        /// <summary>Runs the shared LRU trim on a test folder (never the real cache) and returns the files left.</summary>
        public string HoverTestTrim(string dir, double maxMB)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || !dir.Contains("hover_tests")) return "[]";
                FileCache.TrimLru(dir, (long)(maxMB * 1048576), null, null, null);
                var names = new System.Collections.Generic.List<string>();
                foreach (var f in System.IO.Directory.GetFiles(dir, "*.mp4")) names.Add(System.IO.Path.GetFileName(f));
                names.Sort();
                return JsonConvert.SerializeObject(names);
            }
            catch { return "[]"; }
        }
        /// <summary>Feeds a recorder event ("saving" / "saved" {path}) to the warmer as if a replay was saved.</summary>
        public void HoverTestEvent(string ev, string json) { try { HoverPreview.OnRecorderEvent(ev ?? "", json); } catch { } }
        public string HoverTestKey(string name) { var p = ClipLibrary.PathOf(name ?? ""); return p == null ? "" : (HoverPreview.KeyOf(p) ?? ""); }
        public string HoverTestArgs(string mode) => HoverPreview.Args("SRC", "DST", mode ?? "gpu-frames", 52);
#endif
    }
}
