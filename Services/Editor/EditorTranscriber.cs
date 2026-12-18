// Automatic captions: speech in a clip's sound -> caption items with word timings, using whisper.cpp (downloaded on
// first use into %APPDATA%\SpartaClips\tools\whisper, run as a separate program like ffmpeg).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    /// <summary>One word of a caption: <see cref="T"/> is seconds after the caption's start, <see cref="D"/> its length.</summary>
    internal sealed class CaptionWord
    {
        public double T, D;
        public string W = "";
    }

    /// <summary>One caption. <see cref="Start"/> is in seconds of the transcribed FILE (not of the requested range),
    /// so the editor places it with the item's in-point like any other source time.</summary>
    internal sealed class CaptionItem
    {
        public string Id = "";
        public double Start, Dur;
        public string Text = "";
        public List<CaptionWord> Words = new List<CaptionWord>();
    }

    internal sealed class CaptionResult
    {
        public List<CaptionItem> Items = new List<CaptionItem>();
        /// <summary>Spoken language whisper used ("en", "de", ...).</summary>
        public string Language = "";
        /// <summary>"vulkan" or "cpu".</summary>
        public string Backend = "";
        /// <summary>Time the recognition took.</summary>
        public double Seconds;

        /// <summary>The items in the project format of a captions track ({id,start,dur,text,words:[{t,d,w}]}),
        /// with start shifted by <paramref name="offset"/> (e.g. timeline start - item in-point).</summary>
        public JArray ToJson(double offset = 0)
        {
            static double R(double v) => Math.Round(v, 3);
            return new JArray(Items.Select(i => new JObject
            {
                ["id"] = i.Id,
                ["start"] = R(i.Start + offset),
                ["dur"] = R(i.Dur),
                ["text"] = i.Text,
                ["words"] = new JArray(i.Words.Select(w => new JObject { ["t"] = R(w.T), ["d"] = R(w.D), ["w"] = w.W })),
            }));
        }
    }

    internal static class EditorTranscriber
    {
        public const string ModelFile = "ggml-small-q5_1.bin";   // multilingual, 190 MB, good on CPU
        public const string VadFile = "ggml-silero-v5.1.2.bin";
        // download sources (settable for tests: a local server instead of the internet)
        public static string ModelUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/" + ModelFile;
        public static string VadUrl = "https://huggingface.co/ggml-org/whisper-vad/resolve/main/" + VadFile;
        /// <summary>Tests: a whisper.cpp CPU build zip to use instead of asking GitHub for the latest release.</summary>
        public static string? BuildZipUrl;
        /// <summary>How many downloads were started since the app started (tests check that none start while off).</summary>
        public static int DownloadsStarted;
        /// <summary>About how much the first use downloads (program + speech model + voice detection), for the UI.</summary>
        public const long DownloadBytes = 205_000_000;
        private const long ModelMinBytes = 150_000_000, VadMinBytes = 500_000;

        /// <summary>Tool folder (settable for tests).</summary>
        public static string ToolDir = Path.Combine(EditorHost.AppDataDir, "tools", "whisper");
        /// <summary>How words are grouped into caption items (one line of 42 characters, 1..6 s by default).</summary>
        public static EditorCaptions.Rules Rules = new EditorCaptions.Rules();

        private static string CpuDir => Path.Combine(ToolDir, "cpu");
        private static string VulkanDir => Path.Combine(ToolDir, "vulkan");
        private static string ModelPath => Path.Combine(ToolDir, "models", ModelFile);
        private static string VadPath => Path.Combine(ToolDir, "models", VadFile);
        private static readonly SemaphoreSlim _installGate = new SemaphoreSlim(1, 1);

        /// <summary>True when the program and the models are installed.</summary>
        public static bool Ready => Cli(CpuDir) != null && Big(ModelPath, ModelMinBytes) && Big(VadPath, VadMinBytes);
        public static bool Installing => _installGate.CurrentCount == 0;

        /// <summary>Bytes the speech tools use on disk (0 = not installed).</summary>
        public static long DiskBytes()
        {
            try { return Directory.Exists(ToolDir) ? new DirectoryInfo(ToolDir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : 0; }
            catch { return 0; }
        }

        /// <summary>Deletes the speech tools folder (exactly ToolDir: %APPDATA%\SpartaClips\tools\whisper) and nothing else.
        /// False while they are being downloaded or used, or when the folder is not the whisper folder.</summary>
        public static bool RemoveTools()
        {
            string dir = Path.GetFullPath(ToolDir).TrimEnd('\\');
            if (!string.Equals(Path.GetFileName(dir), "whisper", StringComparison.OrdinalIgnoreCase)) return false;
            if (!_installGate.Wait(0)) return false;
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                EditorHost.Log("[captions] speech tools removed: " + dir);
                return !Directory.Exists(dir);
            }
            catch (Exception ex) { EditorHost.Log("[captions] remove failed: " + ex.Message); return false; }
            finally { _installGate.Release(); }
        }

        /// <summary>Downloads whatever is missing: the whisper.cpp program (a Vulkan build when the release has one,
        /// always the CPU build as the fallback), the speech model and the voice-activity model. Progress 0..1.</summary>
        public static async Task<bool> EnsureAsync(IProgress<double>? progress, CancellationToken ct)
        {
            if (Ready) { progress?.Report(1); return true; }
            await _installGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Ready) { progress?.Report(1); return true; }
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("SpartaClips");
                Directory.CreateDirectory(Path.Combine(ToolDir, "models"));
                // weights: program 10 %, model 85 %, VAD 5 %
                if (Cli(CpuDir) == null)
                {
                    var (tag, cpuUrl, vkUrl) = await LatestBuildAsync(http, ct).ConfigureAwait(false);
                    if (cpuUrl == null) { EditorHost.Log("[captions] no whisper.cpp Windows build found"); return false; }
                    if (vkUrl != null)
                        try { await InstallZipAsync(http, vkUrl, VulkanDir, null, ct).ConfigureAwait(false); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { EditorHost.Log("[captions] Vulkan build not installed: " + ex.Message); }
                    await InstallZipAsync(http, cpuUrl, CpuDir, Sub(progress, 0, 0.10), ct).ConfigureAwait(false);
                    File.WriteAllText(Path.Combine(ToolDir, "version.txt"), tag);
                    EditorHost.Log($"[captions] whisper.cpp {tag} installed{(vkUrl != null ? " (with Vulkan)" : " (CPU)")}");
                }
                if (!Big(ModelPath, ModelMinBytes)) await DownloadAsync(http, ModelUrl, ModelPath, ModelMinBytes, Sub(progress, 0.10, 0.95), ct).ConfigureAwait(false);
                if (!Big(VadPath, VadMinBytes)) await DownloadAsync(http, VadUrl, VadPath, VadMinBytes, Sub(progress, 0.95, 1.0), ct).ConfigureAwait(false);
                progress?.Report(1);
                return Ready;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { EditorHost.Log("[captions] install failed: " + ex.Message); return false; }
            finally { _installGate.Release(); }
        }

        /// <summary>Recognises the speech in [start, end) seconds of a WAV or any media file (its first sound
        /// stream; end &lt;= start = to the end). language: "en", "de", ... or null to detect it. Items are at most
        /// <see cref="Rules"/>.MaxChars long and 1..6 s, with word timings. Downloads the tools first when needed
        /// (that part is the first 30 % of the progress). Throws when the tools or the file are unusable;
        /// OperationCanceledException when cancelled.</summary>
        public static async Task<CaptionResult> TranscribeAsync(string wavOrMediaPath, double start, double end, string? language,
                                                                IProgress<double>? progress, CancellationToken ct)
        {
            if (!File.Exists(wavOrMediaPath)) throw new FileNotFoundException("not found", wavOrMediaPath);
            bool fresh = !Ready;
            if (!await EnsureAsync(fresh ? Sub(progress, 0, 0.3) : null, ct).ConfigureAwait(false))
                throw new InvalidOperationException("the caption tools could not be installed");
            string? ff = await EditorHost.EnsureFfmpeg(null, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("ffmpeg is not available");
            double p0 = fresh ? 0.3 : 0;
            start = Math.Max(0, start);

            string work = Path.Combine(Path.GetTempPath(), "sparta_captions_" + Guid.NewGuid().ToString("N").Substring(0, 10));
            Directory.CreateDirectory(work);
            try
            {
                // whisper reads 16 kHz mono 16-bit WAV
                string wav = Path.Combine(work, "in.wav");
                string range = $"-ss {F(start)}" + (end > start ? $" -t {F(end - start)}" : "");
                var (rc, err) = await RunAsync(ff, $"-hide_banner -nostdin -y -loglevel error {range} -i \"{wavOrMediaPath}\" -map 0:a:0 -vn -ac 1 -ar 16000 -c:a pcm_s16le \"{wav}\"", null, ct).ConfigureAwait(false);
                if (rc != 0 || !File.Exists(wav)) throw new InvalidDataException("no sound to read in " + Path.GetFileName(wavOrMediaPath) + ": " + Tail(err));
                progress?.Report(p0 + (1 - p0) * 0.05);
                if (new FileInfo(wav).Length < 16000) return new CaptionResult { Backend = "none" };   // under half a second

                var sw = Stopwatch.StartNew();
                string lang = string.IsNullOrWhiteSpace(language) ? "auto" : language.Trim().ToLowerInvariant();
                int threads = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);   // leave the game half the cores
                string baseOut = Path.Combine(work, "out");
                string args = $"-m \"{ModelPath}\" -f \"{wav}\" -l {lang} -t {threads} -ml 1 -sow -oj -of \"{baseOut}\" --vad -vm \"{VadPath}\" -sns -pp";
                var whisperProgress = Sub(progress, p0 + (1 - p0) * 0.05, 1.0);
                string backend = "cpu";
                string? cli = Cli(VulkanDir);
                if (cli != null)
                {
                    backend = "vulkan";
                    (rc, err) = await RunAsync(cli, args, whisperProgress, ct).ConfigureAwait(false);
                    if (rc != 0 || !File.Exists(baseOut + ".json")) { EditorHost.Log("[captions] Vulkan run failed, using the CPU: " + Tail(err)); cli = null; }
                }
                if (cli == null)
                {
                    backend = "cpu";
                    cli = Cli(CpuDir) ?? throw new InvalidOperationException("whisper.cpp is missing");
                    (rc, err) = await RunAsync(cli, args, whisperProgress, ct).ConfigureAwait(false);
                    if (rc != 0 || !File.Exists(baseOut + ".json")) throw new InvalidOperationException("speech recognition failed: " + Tail(err));
                }
                var result = Parse(File.ReadAllText(baseOut + ".json", Encoding.UTF8), start);
                result.Backend = backend;
                result.Seconds = sw.Elapsed.TotalSeconds;
                EditorHost.Log($"[captions] {Path.GetFileName(wavOrMediaPath)}: {result.Items.Count} caption(s), language {result.Language}, {backend}, {result.Seconds:0.0} s");
                progress?.Report(1);
                return result;
            }
            finally { try { Directory.Delete(work, true); } catch { } }
        }

        // ───────────────────────────── whisper output -> captions ─────────────────────────────

        /// <summary>whisper.cpp JSON (one entry per word thanks to -ml 1 -sow) -> caption items. Sound tags
        /// ("[Music]", "(laughs)", "*risas*", "♪") and empty tokens are dropped.</summary>
        internal static CaptionResult Parse(string json, double offset)
        {
            var root = JObject.Parse(json);
            var res = new CaptionResult { Language = (string?)root["result"]?["language"] ?? "" };
            var words = new List<EditorCaptions.Word>();
            char? open = null;   // inside a sound tag until its closing mark
            foreach (var e in root["transcription"] as JArray ?? new JArray())
            {
                string text = ((string?)e["text"] ?? "").Trim();
                double from = ((double?)e["offsets"]?["from"] ?? 0) / 1000.0, to = ((double?)e["offsets"]?["to"] ?? 0) / 1000.0;
                if (text.Length == 0) continue;
                if (open != null)
                {
                    if (text.IndexOf(open.Value) >= 0) open = null;
                    continue;
                }
                char first = text[0];
                char? close = first switch { '[' => ']', '(' => ')', '*' => '*', '♪' => '♪', _ => null };
                if (close != null)
                {
                    if (text.Length == 1 || text.IndexOf(close.Value, 1) < 0) open = close;
                    continue;
                }
                if (text.All(ch => !char.IsLetterOrDigit(ch)))
                {
                    // lone punctuation: glue it to the word before
                    if (words.Count > 0) { words[^1].Text += text; words[^1].End = Math.Max(words[^1].End, to + offset); }
                    continue;
                }
                // a word whisper stretches over a long pause (noise after it) is cut to a speakable length
                double end = Math.Min(Math.Max(from, to), from + Math.Max(0.6, 0.12 * text.Length + 0.4));
                words.Add(new EditorCaptions.Word { Start = from + offset, End = end + offset, Text = text });
            }
            int n = 0;
            foreach (var b in EditorCaptions.Layout(words, Rules))
            {
                var item = new CaptionItem { Id = "cap" + (++n).ToString(CultureInfo.InvariantCulture), Start = b.Start, Dur = b.End - b.Start, Text = b.Text.Replace('\n', ' ') };
                for (int i = b.First; i < b.First + b.Count; i++)
                {
                    var w = words[i];
                    double t = Math.Max(0, w.Start - b.Start);
                    item.Words.Add(new CaptionWord { T = t, D = Math.Max(0.01, Math.Min(w.End, b.End) - Math.Max(w.Start, b.Start)), W = w.Text });
                }
                res.Items.Add(item);
            }
            return res;
        }

        // ───────────────────────────── install ─────────────────────────────

        /// <summary>The newest whisper.cpp release that has a 64-bit Windows build ("latest" can be a tag without
        /// files). Returns its tag, the CPU zip and a Vulkan zip when there is one.</summary>
        private static async Task<(string tag, string? cpu, string? vulkan)> LatestBuildAsync(HttpClient http, CancellationToken ct)
        {
            if (!string.IsNullOrEmpty(BuildZipUrl)) return ("test", BuildZipUrl, null);
            string json = await http.GetStringAsync("https://api.github.com/repos/ggml-org/whisper.cpp/releases?per_page=15", ct).ConfigureAwait(false);
            foreach (var rel in JArray.Parse(json).OfType<JObject>())
            {
                if ((bool?)rel["draft"] == true || (bool?)rel["prerelease"] == true) continue;
                var assets = (rel["assets"] as JArray)?.OfType<JObject>().Select(a => (name: (string?)a["name"] ?? "", url: (string?)a["browser_download_url"] ?? "")).ToList();
                if (assets == null) continue;
                var cpu = assets.FirstOrDefault(a => a.name.Equals("whisper-bin-x64.zip", StringComparison.OrdinalIgnoreCase));
                if (cpu.url is not { Length: > 0 }) continue;
                var vk = assets.FirstOrDefault(a => Regex.IsMatch(a.name, @"^whisper-.*vulkan.*x64.*\.zip$", RegexOptions.IgnoreCase) && !a.name.Contains("arm64", StringComparison.OrdinalIgnoreCase));
                return ((string?)rel["tag_name"] ?? "", cpu.url, vk.url is { Length: > 0 } ? vk.url : null);
            }
            return ("", null, null);
        }

        private static async Task InstallZipAsync(HttpClient http, string url, string dir, IProgress<double>? progress, CancellationToken ct)
        {
            string zip = dir + ".zip", staging = dir + ".new";
            try
            {
                await DownloadAsync(http, url, zip, 1000, progress, ct).ConfigureAwait(false);
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
                ZipFile.ExtractToDirectory(zip, staging, true);
                if (Cli(staging) == null) throw new InvalidDataException("whisper-cli.exe missing from " + Path.GetFileName(url));
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                Directory.Move(staging, dir);
            }
            finally
            {
                try { File.Delete(zip); } catch { }
                try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
            }
        }

        private static async Task DownloadAsync(HttpClient http, string url, string dst, long minBytes, IProgress<double>? progress, CancellationToken ct)
        {
            string tmp = dst + ".part";
            Interlocked.Increment(ref DownloadsStarted);
            using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? 0;
                await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fs = File.Create(tmp);
                var buf = new byte[1 << 16];
                long got = 0;
                for (int n; (n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0;)
                {
                    await fs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    got += n;
                    if (total > 0) progress?.Report((double)got / total);
                }
            }
            if (new FileInfo(tmp).Length < minBytes) { File.Delete(tmp); throw new InvalidDataException("download too small: " + url); }
            File.Move(tmp, dst, true);
        }

        // ───────────────────────────── helpers ─────────────────────────────

        private static string? Cli(string dir)
        {
            try { return Directory.Exists(dir) ? Directory.GetFiles(dir, "whisper-cli.exe", SearchOption.AllDirectories).FirstOrDefault() : null; }
            catch { return null; }
        }

        private static bool Big(string path, long min) { try { return File.Exists(path) && new FileInfo(path).Length >= min; } catch { return false; } }

        private static readonly Regex ProgressRx = new Regex(@"progress\s*=\s*(\d+)%", RegexOptions.Compiled);

        /// <summary>Runs a tool hidden at below-normal priority (the user may be playing); whisper's "progress = N%"
        /// lines drive <paramref name="progress"/>. Killed on cancel.</summary>
        private static async Task<(int rc, string err)> RunAsync(string exe, string args, IProgress<double>? progress, CancellationToken ct)
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? ".", StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8,
            };
            using var p = Process.Start(psi) ?? throw new InvalidOperationException(Path.GetFileName(exe) + " did not start");
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } });
            var tail = new Queue<string>();
            async Task Pump(StreamReader r)
            {
                string? line;
                while ((line = await r.ReadLineAsync().ConfigureAwait(false)) != null)
                {
                    var m = ProgressRx.Match(line);
                    if (m.Success) progress?.Report(Math.Clamp(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) / 100.0, 0, 1));
                    lock (tail) { tail.Enqueue(line); while (tail.Count > 12) tail.Dequeue(); }
                }
            }
            await Task.WhenAll(Pump(p.StandardError), Pump(p.StandardOutput), p.WaitForExitAsync(CancellationToken.None)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            lock (tail) return (p.ExitCode, string.Join(" | ", tail));
        }

        private static IProgress<double>? Sub(IProgress<double>? p, double a, double b) =>
            p == null ? null : new Scaled(v => p.Report(a + (b - a) * Math.Clamp(v, 0, 1)));

        private sealed class Scaled : IProgress<double>
        {
            private readonly Action<double> _f;
            public Scaled(Action<double> f) { _f = f; }
            public void Report(double v) => _f(v);
        }

        private static string Tail(string s) => s.Length > 300 ? s.Substring(s.Length - 300) : s;
        private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
