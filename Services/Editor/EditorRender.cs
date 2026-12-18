using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    /// <summary>
    /// Render engine of the multi-clip editor: turns an editor project (docs/EDITOR_PROJECT.md, v1) into ONE ffmpeg
    /// command and runs it. Self-contained (BCL + Newtonsoft.Json only).
    ///
    /// Graph layout:
    ///  - base = color source (canvas size/fps/bg) trimmed to the exact frame count of the project;
    ///  - every visual item becomes one or more "pieces": its own -ss/-t input, fps= (constant rate), crop to the
    ///    visible part of the source, scale to its on-canvas size, yuva420p, opacity (lut on alpha), fades (fade
    ///    alpha=1, absolute times), setpts to its timeline frame; pieces are overlaid in z-order (track order, then
    ///    start, then list order) with enable= windows snapped to the frame grid;
    ///  - a transition is rendered by real xfade between two layers covering the union of both pictures (the outgoing
    ///    item's tail and the incoming item's head, each from its own input): every xfade type looks exactly like
    ///    ffmpeg's; transparent parts are filled with the other picture's colour at alpha 0 so straight-alpha mixing
    ///    stays correct; with nothing to transition from, the outgoing layer is fully transparent;
    ///  - every sound source (game stream / mic / chat sidecar / music) is cut, levelled, faded, delayed to its
    ///    timeline sample and mixed with amix normalize=0, then alimiter 0.95, padded/trimmed to the project length;
    ///    mono sources play at full level on both channels.
    /// Times are snapped to the canvas frame grid (audio follows the same snapped times) so picture and sound agree.
    /// A long graph goes to a temp file via "-/filter_complex" (this ffmpeg master no longer has -filter_complex_script).
    /// </summary>
    internal static class EditorRender
    {
        /// <summary>Diagnostics hook (ffmpeg failures, skipped items). Null = silent.</summary>
        public static Action<string>? Log;

        /// <summary>ffprobe used by BuildArgs to read source sizes / audio presence. RenderAsync fills it from the
        /// ffmpeg folder when unset; BuildArgs alone falls back to "ffprobe" on PATH.</summary>
        public static string? FfprobePath { get; set; }

        private const int AudioRate = 48000;
        private const int ScriptThreshold = 8000;      // graph longer than this goes to a file (-/filter_complex)
        private const int MaxCommandLine = 32000;      // Windows CreateProcess limit is 32767
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private static readonly HashSet<string> TransitionTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "fade", "fadeblack", "fadewhite", "wipeleft", "wiperight", "wipeup", "wipedown",
            "slideleft", "slideright", "slideup", "slidedown", "circleopen", "circleclose", "dissolve", "zoomin"
        };

        // ───────────────────────────── public API ─────────────────────────────

        /// <summary>Complete ffmpeg argument string (inputs, one filter graph, maps, encoder, audio, +faststart).
        /// <paramref name="videoEncoderArgs"/> is the codec snippet ("-c:v libx264 -preset veryfast -crf 18");
        /// -g, -pix_fmt, -r and the audio settings are added here. Throws on an unusable project.
        /// If the graph is long it is written to a temp file (path inside the returned args).</summary>
        public static string BuildArgs(string projectJson, string outPath, string videoEncoderArgs, out double totalSeconds)
            => BuildCore(projectJson, outPath, videoEncoderArgs, out totalSeconds, out _);

        /// <summary>Render the project to <paramref name="outPath"/> (written to a temp file next to it, moved into
        /// place only on success). Progress 0..1. Cancellation kills ffmpeg and returns false (no exception, no
        /// output left behind). Failures return false and log the last ffmpeg stderr lines through <see cref="Log"/>.</summary>
        public static async Task<bool> RenderAsync(string ffmpegPath, string projectJson, string outPath, string videoEncoderArgs,
                                                   IProgress<double>? progress, CancellationToken ct)
        {
            string? tmp = null, script = null;
            Process? p = null;
            try
            {
                if (string.IsNullOrEmpty(FfprobePath) || !File.Exists(FfprobePath))
                {
                    string? dir = Path.GetDirectoryName(ffmpegPath);
                    string cand = dir == null ? "" : Path.Combine(dir, "ffprobe.exe");
                    if (File.Exists(cand)) FfprobePath = cand;
                }
                string full = Path.GetFullPath(outPath);
                string outDir = Path.GetDirectoryName(full) ?? ".";
                Directory.CreateDirectory(outDir);
                // not ".mp4": the clip folder watcher must not pick up a half-written render
                tmp = Path.Combine(outDir, Path.GetFileName(full) + ".rendering-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp");

                // probing runs ffprobe per source: keep it off the caller's (UI) thread
                string tmpPath = tmp;
                var built = await Task.Run(() =>
                {
                    string a = BuildCore(projectJson, tmpPath, videoEncoderArgs, out double t, out string? sp, full);
                    return (args: a, total: t, script: sp);
                }).ConfigureAwait(false);
                string args = built.args;
                double total = built.total;
                script = built.script;
                ct.ThrowIfCancellationRequested();

                var psi = new ProcessStartInfo(ffmpegPath, "-progress pipe:1 -nostats -loglevel error " + args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = false,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                p = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg did not start");
                try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }

                var errLines = new Queue<string>();
                var proc = p;
                long lastAdvanceTicks = Environment.TickCount64;
                long lastOutUs = -1;
                bool stalled = false;

                Task errTask = Task.Run(async () =>
                {
                    string? line;
                    while ((line = await proc.StandardError.ReadLineAsync().ConfigureAwait(false)) != null)
                        lock (errLines) { errLines.Enqueue(line); while (errLines.Count > 40) errLines.Dequeue(); }
                });
                Task outTask = Task.Run(async () =>
                {
                    string? line;
                    while ((line = await proc.StandardOutput.ReadLineAsync().ConfigureAwait(false)) != null)
                    {
                        if (line.StartsWith("out_time_us=", StringComparison.Ordinal) || line.StartsWith("out_time_ms=", StringComparison.Ordinal))
                        {
                            if (long.TryParse(line.AsSpan(line.IndexOf('=') + 1), NumberStyles.Integer, Inv, out long us) && us >= 0)
                            {
                                if (us > lastOutUs) { lastOutUs = us; Interlocked.Exchange(ref lastAdvanceTicks, Environment.TickCount64); }
                                if (total > 0) progress?.Report(Math.Clamp(us / 1e6 / total, 0, 1));
                            }
                        }
                    }
                });

                using (ct.Register(() => KillQuietly(proc)))
                {
                    // Stall watchdog: a broken input normally errors at once; this only catches a wedged ffmpeg.
                    Task exited = p.WaitForExitAsync(CancellationToken.None);
                    while (!exited.IsCompleted)
                    {
                        await Task.WhenAny(exited, Task.Delay(1000)).ConfigureAwait(false);
                        if (!exited.IsCompleted && !stalled && Environment.TickCount64 - Interlocked.Read(ref lastAdvanceTicks) > 180_000)
                        {
                            stalled = true;
                            KillQuietly(p);
                        }
                    }
                    await exited.ConfigureAwait(false);
                    await Task.WhenAll(errTask, outTask).ConfigureAwait(false);
                }

                if (ct.IsCancellationRequested)
                {
                    Log?.Invoke("[editor] render cancelled");
                    return false;
                }
                if (p.ExitCode != 0 || stalled || !File.Exists(tmp) || new FileInfo(tmp).Length == 0)
                {
                    string tail;
                    lock (errLines) tail = string.Join(" | ", errLines.Skip(Math.Max(0, errLines.Count - 15)));
                    Log?.Invoke($"[editor] ffmpeg failed (exit {p.ExitCode}{(stalled ? ", stalled" : "")}): {tail}");
                    return false;
                }
                File.Move(tmp, full, true);
                tmp = null;
                progress?.Report(1.0);
                return true;
            }
            catch (Exception ex)
            {
                if (p != null) KillQuietly(p);
                if (ct.IsCancellationRequested) Log?.Invoke("[editor] render cancelled");
                else Log?.Invoke("[editor] render failed: " + ex.Message);
                return false;
            }
            finally
            {
                if (p != null) { try { if (!p.HasExited) p.WaitForExit(5000); } catch { } p.Dispose(); }
                if (tmp != null) TryDelete(tmp);
                if (script != null) TryDelete(script);
            }
        }

        // ───────────────────────────── model ─────────────────────────────

        private sealed class TrackDef
        {
            public string Id = "";
            public bool IsVideo;
            public bool Muted, Hidden;
            public int Index;
        }

        private struct RectD
        {
            public double X, Y, W, H;
            public RectD(double x, double y, double w, double h) { X = x; Y = y; W = w; H = h; }
        }

        private sealed class Geo
        {
            public int SrcX, SrcY, SrcW, SrcH;   // crop of the (rotated) source, even
            public int DstX, DstY, DstW, DstH;   // visible picture on the canvas, even, inside the canvas
        }

        private sealed class SoundDef { public bool On; public double Vol = 1; public string? Path; }

        private sealed class ItemDef
        {
            public string Id = "";
            public int ListIndex;
            public TrackDef Track = null!;
            public string Kind = "";             // video | image | audio
            public string Src = "";
            public long Sf, Ef;                  // timeline frames [Sf, Ef)
            public double In;
            public RectD Crop, Box;
            public string Fit = "contain";
            public double Opacity = 1, FadeIn, FadeOut, Vol = 1;
            public string? TransType;
            public double TransDur;
            public SoundDef Game = new SoundDef { On = true }, Mic = new SoundDef(), Chat = new SoundDef();
            public ProbeInfo? Probe;
            public Geo? Geo;
            public long N => Ef - Sf;
        }

        private sealed class TransDef
        {
            public ItemDef? A;
            public ItemDef B = null!;
            public long Start, Frames;
            public string Type = "fade";
        }

        private sealed class ProbeInfo
        {
            public int Width, Height;
            public bool HasVideo, HasAudio;
            public int AudioChannels;  // of the first audio stream
            public double Duration;    // 0 = unknown
        }

        private sealed class Ctx
        {
            public long FpsNum, FpsDen;
            public int W, H;
            public readonly List<string> Inputs = new List<string>();
            public readonly List<string> Chains = new List<string>();
            public int Label;
            public string L(string p) => "[" + p + (Label++).ToString(Inv) + "]";
            public double Sec(long frames) => (double)frames * FpsDen / FpsNum;
            public string Rate => FpsDen == 1 ? FpsNum.ToString(Inv) : FpsNum.ToString(Inv) + "/" + FpsDen.ToString(Inv);
            public int AddInput(string opts, string path)
            {
                Inputs.Add(opts + " -i " + Q(path));
                return Inputs.Count - 1;
            }
        }

        // ───────────────────────────── builder ─────────────────────────────

        private static string BuildCore(string projectJson, string outPath, string videoEncoderArgs, out double totalSeconds,
                                        out string? scriptPath, string? finalOutPath = null)
        {
            scriptPath = null;
            JObject root = JObject.Parse(projectJson);
            var c = new Ctx();

            // canvas
            var canvas = root["canvas"] as JObject ?? new JObject();
            c.W = Even(Math.Clamp((int)Num(canvas["w"], 1920), 2, 16384));
            c.H = Even(Math.Clamp((int)Num(canvas["h"], 1080), 2, 16384));
            (c.FpsNum, c.FpsDen) = FpsRational(Num(canvas["fps"], 60));
            string bg = ParseColor(Str(canvas["bg"]) ?? "#000000");

            // tracks
            var tracks = new Dictionary<string, TrackDef>(StringComparer.Ordinal);
            if (root["tracks"] is JArray ta)
            {
                int ti = 0;
                foreach (var t in ta.OfType<JObject>())
                {
                    string id = Str(t["id"]) ?? "";
                    if (id.Length == 0 || tracks.ContainsKey(id)) continue;
                    tracks[id] = new TrackDef
                    {
                        Id = id,
                        IsVideo = !string.Equals(Str(t["kind"]), "audio", StringComparison.OrdinalIgnoreCase),
                        Muted = Bool(t["muted"], false),
                        Hidden = Bool(t["hidden"], false),
                        Index = ti++,
                    };
                }
            }

            // items
            var items = new List<ItemDef>();
            if (root["items"] is JArray ia)
            {
                int li = 0;
                foreach (var jo in ia.OfType<JObject>())
                {
                    var it = ParseItem(jo, li++, tracks, c);
                    if (it != null) items.Add(it);
                }
            }

            // project length
            long nFrames;
            double durReq = Num(root["duration"], 0);
            if (durReq > 0) nFrames = (long)Math.Round(durReq * c.FpsNum / c.FpsDen);
            else nFrames = items.Count == 0 ? 0 : items.Max(i => i.Ef);
            if (nFrames < 1) throw new ArgumentException("the project is empty (no items and no duration)");
            totalSeconds = c.Sec(nFrames);
            long totalSamples = (long)Math.Round(totalSeconds * AudioRate);
            items = items.Where(i => i.Sf < nFrames).ToList();   // starts after the end: nothing to show or hear

            // refuse to overwrite a source
            string outFull = Path.GetFullPath(finalOutPath ?? outPath);
            foreach (var it in items)
                foreach (var pth in new[] { it.Src, it.Mic.Path, it.Chat.Path })
                    if (!string.IsNullOrEmpty(pth) && string.Equals(SafeFull(pth!), outFull, StringComparison.OrdinalIgnoreCase))
                        throw new ArgumentException("the output path is one of the project's sources: " + pth);

            // probe + geometry
            foreach (var it in items)
            {
                if (it.Kind == "audio") continue;
                bool needed = !it.Track.Hidden || (it.Kind == "video" && !it.Track.Muted);   // hidden track: only its sound matters
                if (!needed) continue;
                if (!File.Exists(it.Src)) throw new FileNotFoundException("source not found: " + it.Src);
                it.Probe = Probe(it.Src);
                if (!it.Probe.HasVideo && it.Kind == "image") throw new InvalidDataException("not an image: " + it.Src);
                if (!it.Track.Hidden && it.Probe.HasVideo && it.Opacity > 0.0005) it.Geo = Geometry(it, c);
            }
            foreach (var it in items)
                if (it.Kind == "audio" && !it.Track.Muted && it.Vol > 0 && !File.Exists(it.Src))
                    throw new FileNotFoundException("audio source not found: " + it.Src);

            // ── video ──
            string cur = c.L("v");
            c.Chains.Add($"color=c={bg}:s={c.W}x{c.H}:r={c.Rate},format=yuv420p,trim=end_frame={nFrames},setsar=1{cur}");

            var visuals = items.Where(i => i.Kind != "audio" && i.Geo != null && i.Track.IsVideo && !i.Track.Hidden)
                               .OrderBy(i => i.Track.Index).ThenBy(i => i.Sf).ThenBy(i => i.ListIndex).ToList();

            // transitions (entering items)
            var transitions = new List<TransDef>();
            foreach (var b in visuals)
            {
                if (b.TransType == null || b.TransDur <= 0) continue;
                long want = (long)Math.Round(b.TransDur * c.FpsNum / c.FpsDen);
                // the outgoing item: same track, started earlier, and ENDS inside the transition (a.end ≈ b.start + dur;
                // 2 frames of slack for rounding). An item that keeps running under B is not replaced by B.
                ItemDef? a = null;
                long target = b.Sf + want, slack = 2;
                foreach (var cand in visuals)
                {
                    if (cand == b || cand.Track != b.Track) continue;
                    if (cand.Sf >= b.Sf || cand.Ef <= b.Sf || cand.Ef > target + slack) continue;
                    long dist = Math.Abs(cand.Ef - target), best = a == null ? long.MaxValue : Math.Abs(a.Ef - target);
                    if (a == null || dist < best || (dist == best && Z(cand) > Z(a))) a = cand;
                }
                long d = Math.Min(want, b.N);
                if (a != null) d = Math.Min(d, a.Ef - b.Sf);
                if (d < 1) continue;
                transitions.Add(new TransDef { A = a, B = b, Start = b.Sf, Frames = d, Type = b.TransType });
            }

            // draw ops in z-order: (track, start, list index); a transition sits at its incoming item's place
            var ops = new List<(int track, long sf, int li, int sub, Action draw)>();
            foreach (var it in visuals)
            {
                var head = transitions.FirstOrDefault(t => t.B == it);
                var intervals = new List<(long a, long b)> { (it.Sf + (head?.Frames ?? 0), it.Ef) };
                foreach (var t in transitions.Where(t => t.A == it))
                    intervals = Subtract(intervals, t.Start, t.Start + t.Frames);
                intervals = intervals.Where(iv => iv.b > iv.a).ToList();
                var item = it;
                if (intervals.Count > 0)
                {
                    var ivs = intervals;
                    ops.Add((it.Track.Index, it.Sf, it.ListIndex, 1, () =>
                    {
                        long from = ivs.Min(v => v.a), to = ivs.Max(v => v.b);
                        string piece = VideoPiece(c, item, from - item.Sf, to - from);
                        string en = string.Join("+", ivs.Select(v => $"between(t,{F(c.Sec(v.a) - c.Sec(1) / 2)},{F(c.Sec(v.b) - c.Sec(1) / 2)})"));
                        string next = c.L("v");
                        c.Chains.Add($"{cur}{piece}overlay=x={item.Geo!.DstX}:y={item.Geo.DstY}:eof_action=pass:enable='{en}'{next}");
                        cur = next;
                    }));
                }
                if (head != null)
                {
                    var tr = head;
                    ops.Add((it.Track.Index, it.Sf, it.ListIndex, 0, () =>
                    {
                        string layer = TransitionLayer(c, tr, out int rx, out int ry);
                        string en = $"between(t,{F(c.Sec(tr.Start) - c.Sec(1) / 2)},{F(c.Sec(tr.Start + tr.Frames) - c.Sec(1) / 2)})";
                        string next = c.L("v");
                        c.Chains.Add($"{cur}{layer}overlay=x={rx}:y={ry}:eof_action=pass:enable='{en}'{next}");
                        cur = next;
                    }));
                }
            }
            foreach (var op in ops.OrderBy(o => o.track).ThenBy(o => o.sf).ThenBy(o => o.li).ThenBy(o => o.sub)) op.draw();
            c.Chains.Add($"{cur}format=yuv420p,setsar=1[vout]");

            // ── audio ──
            var sounds = new List<string>();
            foreach (var it in items.OrderBy(i => i.ListIndex))
            {
                if (it.Track.Muted || it.N < 1) continue;
                var fades = new List<string>();
                double len = c.Sec(it.N);
                if (it.FadeIn > 0) fades.Add($"afade=t=in:st=0:d={F(Math.Min(it.FadeIn, len))}");
                if (it.FadeOut > 0) { double fo = Math.Min(it.FadeOut, len); fades.Add($"afade=t=out:st={F(len - fo)}:d={F(fo)}"); }
                var head = transitions.FirstOrDefault(t => t.B == it);
                if (head != null) fades.Add($"afade=t=in:st=0:d={F(c.Sec(head.Frames))}");
                foreach (var t in transitions.Where(t => t.A == it))
                    fades.Add($"afade=t=out:st={F(c.Sec(t.Start - it.Sf))}:d={F(c.Sec(t.Frames))}");

                if (it.Kind == "audio")
                {
                    if (it.Vol <= 0) continue;
                    var pr = Probe(it.Src);
                    if (!pr.HasAudio) { Log?.Invoke($"[editor] {it.Id}: no sound in {it.Src}, skipped"); continue; }
                    sounds.Add(AudioSource(c, it.Src, it.In, it, it.Vol, pr.AudioChannels, fades));
                }
                else if (it.Kind == "video")
                {
                    if (it.Game.On && it.Game.Vol > 0 && it.Probe != null && it.Probe.HasAudio)
                        sounds.Add(AudioSource(c, it.Src, it.In, it, it.Game.Vol, it.Probe.AudioChannels, fades));
                    foreach (var side in new[] { it.Mic, it.Chat })
                    {
                        if (!side.On || side.Vol <= 0 || string.IsNullOrWhiteSpace(side.Path)) continue;
                        if (!File.Exists(side.Path)) { Log?.Invoke($"[editor] {it.Id}: sidecar missing, skipped: {side.Path}"); continue; }
                        ProbeInfo spr;
                        try { spr = Probe(side.Path!); }
                        catch (Exception ex) { Log?.Invoke($"[editor] {it.Id}: sidecar unreadable, skipped: {ex.Message}"); continue; }
                        if (!spr.HasAudio) continue;
                        sounds.Add(AudioSource(c, side.Path!, it.In, it, side.Vol, spr.AudioChannels, fades));
                    }
                }
            }
            if (sounds.Count == 0)
                c.Chains.Add($"anullsrc=r={AudioRate}:cl=stereo,atrim=end_sample={totalSamples}[aout]");
            else
            {
                string mix = sounds.Count == 1 ? sounds[0] + "anull,"
                                               : string.Concat(sounds) + $"amix=inputs={sounds.Count}:normalize=0:duration=longest:dropout_transition=0,";
                c.Chains.Add($"{mix}alimiter=limit=0.95:level=0:latency=1,aresample={AudioRate},aformat=sample_fmts=fltp:sample_rates={AudioRate}:channel_layouts=stereo,apad=whole_len={totalSamples},atrim=end_sample={totalSamples}[aout]");
            }

            // ── assemble ──
            string graph = string.Join(";", c.Chains);
            string graphArg;
            if (graph.Length > ScriptThreshold)
            {
                try   // graphs left behind by BuildArgs-only callers or a crash
                {
                    foreach (var old in Directory.EnumerateFiles(Path.GetTempPath(), "sparta_editor_graph_*.txt"))
                        if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-1)) TryDelete(old);
                }
                catch { }
                scriptPath = Path.Combine(Path.GetTempPath(), "sparta_editor_graph_" + Guid.NewGuid().ToString("N") + ".txt");
                File.WriteAllText(scriptPath, graph, new UTF8Encoding(false));
                graphArg = "-/filter_complex " + Q(scriptPath);
            }
            else graphArg = "-filter_complex " + Q(graph);

            long gop = Math.Max(1, (long)Math.Floor(2.0 * c.FpsNum / c.FpsDen));
            var sb = new StringBuilder();
            sb.Append("-hide_banner -nostdin -y ");
            foreach (var inp in c.Inputs) sb.Append(inp).Append(' ');
            sb.Append(graphArg).Append(' ');
            sb.Append("-map \"[vout]\" -map \"[aout]\" ");
            sb.Append((videoEncoderArgs ?? "").Trim()).Append(' ');
            sb.Append($"-g {gop} -pix_fmt yuv420p -r {c.Rate} -fps_mode cfr ");
            sb.Append($"-c:a aac -b:a 192k -ar {AudioRate} -ac 2 ");
            sb.Append("-movflags +faststart -f mp4 ").Append(Q(outPath));
            string args = sb.ToString();
            if (args.Length > MaxCommandLine)
            {
                if (scriptPath != null) TryDelete(scriptPath);
                throw new ArgumentException($"the project has too many sources for one ffmpeg command ({c.Inputs.Count} inputs)");
            }
            return args;
        }

        private static long Z(ItemDef i) => i.Sf * 100000 + i.ListIndex;

        private static ItemDef? ParseItem(JObject jo, int listIndex, Dictionary<string, TrackDef> tracks, Ctx c)
        {
            string id = Str(jo["id"]) ?? ("#" + listIndex.ToString(Inv));
            string trackId = Str(jo["track"]) ?? "";
            if (!tracks.TryGetValue(trackId, out var track)) { Log?.Invoke($"[editor] {id}: unknown track '{trackId}', skipped"); return null; }
            string kind = (Str(jo["type"]) ?? "video").ToLowerInvariant();
            if (kind != "video" && kind != "image" && kind != "audio") { Log?.Invoke($"[editor] {id}: unknown type '{kind}', skipped"); return null; }
            if ((kind == "audio") == track.IsVideo) { Log?.Invoke($"[editor] {id}: {kind} item on a {(track.IsVideo ? "video" : "audio")} track, skipped"); return null; }
            string src = Str(jo["src"]) ?? "";
            if (src.Length == 0) { Log?.Invoke($"[editor] {id}: no src, skipped"); return null; }

            double start = Num(jo["start"], 0), dur = Num(jo["dur"], 0), inP = kind == "image" ? 0 : Math.Max(0, Num(jo["in"], 0));
            if (start < 0) { dur += start; if (kind != "image") inP -= start; start = 0; }
            if (dur <= 0) return null;
            long sf = (long)Math.Round(start * c.FpsNum / c.FpsDen), ef = (long)Math.Round((start + dur) * c.FpsNum / c.FpsDen);
            if (ef <= sf) return null;

            var it = new ItemDef
            {
                Id = id, ListIndex = listIndex, Track = track, Kind = kind, Src = src, Sf = sf, Ef = ef, In = inP,
                Crop = ParseRect(jo["crop"]), Box = ParseRect(jo["box"]),
                Fit = (Str(jo["fit"]) ?? "contain").ToLowerInvariant(),
                Opacity = Math.Clamp(Num(jo["opacity"], 1), 0, 1),
                FadeIn = Math.Max(0, Num(jo["fadeIn"], 0)),
                FadeOut = Math.Max(0, Num(jo["fadeOut"], 0)),
                Vol = Math.Max(0, Num(jo["vol"], 1)),
            };
            if (it.Fit != "contain" && it.Fit != "cover" && it.Fit != "fill") it.Fit = "contain";
            if (jo["trans"] is JObject tr)
            {
                string tt = (Str(tr["type"]) ?? "").ToLowerInvariant();
                double td = Num(tr["dur"], 0);
                if (TransitionTypes.Contains(tt) && td > 0) { it.TransType = tt; it.TransDur = td; }
                else if (tt.Length > 0) Log?.Invoke($"[editor] {id}: transition '{tt}' ignored");
            }
            if (jo["audio"] is JObject au)
            {
                it.Game = ParseSound(au["game"], true);
                it.Mic = ParseSound(au["mic"], false);
                it.Chat = ParseSound(au["chat"], false);
            }
            return it;
        }

        private static SoundDef ParseSound(JToken? t, bool defOn)
        {
            if (t is not JObject o) return new SoundDef { On = defOn };
            return new SoundDef { On = Bool(o["on"], defOn), Vol = Math.Max(0, Num(o["vol"], 1)), Path = Str(o["path"]) };
        }

        private static RectD ParseRect(JToken? t)
        {
            if (t is not JObject o) return new RectD(0, 0, 1, 1);
            return new RectD(Num(o["x"], 0), Num(o["y"], 0), Num(o["w"], 1), Num(o["h"], 1));
        }

        /// <summary>Source crop + visible canvas rectangle (cut to the canvas), all even pixels. Null = nothing visible.</summary>
        private static Geo? Geometry(ItemDef it, Ctx c)
        {
            var pr = it.Probe!;
            double sw = pr.Width, sh = pr.Height;
            if (sw < 2 || sh < 2) return null;
            // crop (fractions of the source), clamped to the frame
            double cx0 = Math.Clamp(it.Crop.X, 0, 1) * sw, cy0 = Math.Clamp(it.Crop.Y, 0, 1) * sh;
            double cx1 = Math.Clamp(it.Crop.X + it.Crop.W, 0, 1) * sw, cy1 = Math.Clamp(it.Crop.Y + it.Crop.H, 0, 1) * sh;
            if (cx1 - cx0 < 2 || cy1 - cy0 < 2) { cx0 = 0; cy0 = 0; cx1 = sw; cy1 = sh; }
            double cw = cx1 - cx0, ch = cy1 - cy0;

            double bx = it.Box.X * c.W, by = it.Box.Y * c.H, bw = it.Box.W * c.W, bh = it.Box.H * c.H;
            if (bw < 1 || bh < 1) return null;

            // destination rect (unclipped) and the source rect that maps onto it
            double dx, dy, dw, dh, sx = cx0, sy = cy0, sW = cw, sH = ch;
            if (it.Fit == "fill") { dx = bx; dy = by; dw = bw; dh = bh; }
            else if (it.Fit == "cover")
            {
                double s = Math.Max(bw / cw, bh / ch);
                sW = bw / s; sH = bh / s; sx = cx0 + (cw - sW) / 2; sy = cy0 + (ch - sH) / 2;
                dx = bx; dy = by; dw = bw; dh = bh;
            }
            else
            {
                double s = Math.Min(bw / cw, bh / ch);
                dw = cw * s; dh = ch * s; dx = bx + (bw - dw) / 2; dy = by + (bh - dh) / 2;
            }
            // cut to the canvas, carrying the cut back to the source
            double kx = sW / dw, ky = sH / dh;
            double vx0 = Math.Max(dx, 0), vy0 = Math.Max(dy, 0), vx1 = Math.Min(dx + dw, c.W), vy1 = Math.Min(dy + dh, c.H);
            if (vx1 - vx0 < 2 || vy1 - vy0 < 2) return null;
            double ssx0 = sx + (vx0 - dx) * kx, ssy0 = sy + (vy0 - dy) * ky, ssx1 = sx + (vx1 - dx) * kx, ssy1 = sy + (vy1 - dy) * ky;

            var g = new Geo();
            g.DstX = Even(vx0); g.DstY = Even(vy0);
            int dx1 = Math.Min(Even(vx1), Even(c.W)), dy1 = Math.Min(Even(vy1), Even(c.H));
            g.DstW = dx1 - g.DstX; g.DstH = dy1 - g.DstY;
            if (g.DstW < 2 || g.DstH < 2) return null;
            g.SrcX = Math.Clamp(Even(ssx0), 0, Math.Max(0, (int)sw - 2));
            g.SrcY = Math.Clamp(Even(ssy0), 0, Math.Max(0, (int)sh - 2));
            int sx1 = Math.Clamp(Even(ssx1), g.SrcX + 2, (int)sw & ~1), sy1 = Math.Clamp(Even(ssy1), g.SrcY + 2, (int)sh & ~1);
            g.SrcW = Math.Max(2, sx1 - g.SrcX); g.SrcH = Math.Max(2, sy1 - g.SrcY);
            return g;
        }

        /// <summary>One picture piece of an item: local frames [localStart, localStart+n) of the item, as a yuva420p
        /// stream of the visible size, constant rate, pts = timeline frame (tb 1/fps), opacity and fades applied.</summary>
        private static string VideoPiece(Ctx c, ItemDef it, long localStart, long n)
        {
            var g = it.Geo!;
            var pr = it.Probe!;
            var f = new List<string>();
            string head;
            bool fullFrame = g.SrcX == 0 && g.SrcY == 0 && g.SrcW == pr.Width && g.SrcH == pr.Height;
            string crop = fullFrame ? "" : $"crop={g.SrcW}:{g.SrcH}:{g.SrcX}:{g.SrcY}";
            if (it.Kind == "image")
            {
                int k = c.AddInput("-an -sn -dn", it.Src);
                head = $"[{k}:v]";
                if (crop.Length > 0) f.Add(crop);
                f.Add($"scale={g.DstW}:{g.DstH}:flags=bicubic");
                f.Add("format=yuva420p");
                f.Add("setsar=1");
                f.Add("loop=loop=-1:size=1:start=0");
                f.Add($"settb={c.FpsDen}/{c.FpsNum}");
                f.Add("setpts=N");
                f.Add($"trim=end_frame={n}");
                f.Add($"fps={c.Rate}");
            }
            else
            {
                double ss = it.In + c.Sec(localStart);
                double dur = pr.Duration;
                if (dur > 0 && ss > dur - 0.25) ss = Math.Max(0, dur - 0.25);   // past the end: freeze the last frames
                // -reinit_filter 0: a source whose frame size/format changes mid-stream (window captures) must not
                // rebuild the whole timeline graph; scale copes with the change, and pins the size before a crop
                int k = c.AddInput($"-an -sn -dn -reinit_filter 0 -ss {F(ss)} -t {F(c.Sec(n) + 0.25)}", it.Src);
                head = $"[{k}:v]";
                f.Add($"fps={c.Rate}:start_time=0");
                f.Add($"tpad=stop_mode=clone:stop={n}");
                f.Add($"trim=end_frame={n}");
                if (crop.Length > 0) { f.Add($"scale={pr.Width}:{pr.Height}"); f.Add(crop); }
                f.Add($"scale={g.DstW}:{g.DstH}:flags=bicubic");
                f.Add("format=yuva420p");
                f.Add("setsar=1");
            }
            long abs = it.Sf + localStart;
            f.Add($"setpts=PTS-STARTPTS+{abs}");
            if (it.Opacity < 0.9995) f.Add($"lut=a='val*{F(it.Opacity)}'");
            double pieceA = c.Sec(abs), pieceB = c.Sec(abs + n), itA = c.Sec(it.Sf), itB = c.Sec(it.Ef);
            if (it.FadeIn > 0)
            {
                double d = Math.Min(it.FadeIn, itB - itA);
                if (pieceA < itA + d) f.Add($"fade=t=in:st={F(itA)}:d={F(d)}:alpha=1");
            }
            if (it.FadeOut > 0)
            {
                double d = Math.Min(it.FadeOut, itB - itA);
                if (pieceB > itB - d) f.Add($"fade=t=out:st={F(itB - d)}:d={F(d)}:alpha=1");
            }
            string lbl = c.L("p");
            c.Chains.Add(head + string.Join(",", f) + lbl);
            return lbl;
        }

        /// <summary>xfade between the outgoing item's tail (or nothing) and the incoming item's head, both padded to
        /// the union of their pictures. Returns the layer label and its canvas position.</summary>
        private static string TransitionLayer(Ctx c, TransDef t, out int rx, out int ry)
        {
            var gb = t.B.Geo!;
            int x0 = gb.DstX, y0 = gb.DstY, x1 = gb.DstX + gb.DstW, y1 = gb.DstY + gb.DstH;
            if (t.A != null)
            {
                var ga = t.A.Geo!;
                x0 = Math.Min(x0, ga.DstX); y0 = Math.Min(y0, ga.DstY);
                x1 = Math.Max(x1, ga.DstX + ga.DstW); y1 = Math.Max(y1, ga.DstY + ga.DstH);
            }
            rx = x0; ry = y0;
            int rw = x1 - x0, rh = y1 - y0;

            string Pad(string lbl, Geo g)
            {
                if (g.DstX == x0 && g.DstY == y0 && g.DstW == rw && g.DstH == rh) return lbl;
                string o = c.L("q");
                c.Chains.Add($"{lbl}pad={rw}:{rh}:{g.DstX - x0}:{g.DstY - y0}:color=black@0{o}");
                return o;
            }

            string pb = Pad(VideoPiece(c, t.B, 0, t.Frames), gb);
            string la, lb;
            if (t.A != null)
            {
                string pa = Pad(VideoPiece(c, t.A, t.Start - t.A.Sf, t.Frames), t.A.Geo!);
                string a1 = c.L("s"), a2 = c.L("s"), b1 = c.L("s"), b2 = c.L("s"), a0 = c.L("z"), b0 = c.L("z");
                c.Chains.Add($"{pa}split{a1}{a2}");
                c.Chains.Add($"{pb}split{b1}{b2}");
                c.Chains.Add($"{a2}lut=a=0{a0}");
                c.Chains.Add($"{b2}lut=a=0{b0}");
                la = c.L("x"); lb = c.L("x");
                // straight alpha: under each picture lies the other one's colour at alpha 0, so mixing never darkens
                c.Chains.Add($"{b0}{a1}overlay=x=0:y=0:eof_action=pass:format=yuv420{la}");
                c.Chains.Add($"{a0}{b1}overlay=x=0:y=0:eof_action=pass:format=yuv420{lb}");
            }
            else
            {
                string b1 = c.L("s"), b2 = c.L("s");
                c.Chains.Add($"{pb}split{b1}{b2}");
                la = c.L("x");
                c.Chains.Add($"{b2}lut=a=0{la}");
                lb = b1;
            }
            string fa = c.L("y"), fb = c.L("y"), outL = c.L("t");
            c.Chains.Add($"{la}format=yuva420p{fa}");
            c.Chains.Add($"{lb}format=yuva420p{fb}");
            c.Chains.Add($"{fa}{fb}xfade=transition={t.Type}:duration={F(c.Sec(t.Frames))}:offset=0," +
                         $"format=yuva420p,trim=end_frame={t.Frames},setpts=PTS-STARTPTS+{t.Start}{outL}");
            return outL;
        }

        /// <summary>One sound source of an item: cut to the item, on the 48 kHz stereo clock, level, fades, delayed
        /// to its timeline position.</summary>
        private static string AudioSource(Ctx c, string path, double inPoint, ItemDef it, double vol, int channels, List<string> fades)
        {
            double len = c.Sec(it.N);
            int k = c.AddInput($"-vn -sn -dn -ss {F(inPoint)} -t {F(len + 0.1)}", path);
            var f = new List<string> { $"aresample={AudioRate}:async=1:min_hard_comp=0.01:first_pts=0" };
            if (channels == 1) f.Add("pan=stereo|c0=c0|c1=c0");   // mono plays at full level on both sides (like the browser preview)
            f.Add($"aformat=sample_fmts=fltp:sample_rates={AudioRate}:channel_layouts=stereo");
            f.Add($"atrim=end_sample={(long)Math.Round(len * AudioRate)}");
            if (Math.Abs(vol - 1) > 1e-4) f.Add($"volume={F(vol)}");
            f.AddRange(fades);
            long delay = (long)Math.Round(c.Sec(it.Sf) * AudioRate);
            if (delay > 0) f.Add($"adelay=delays={delay}S:all=1");
            string lbl = c.L("a");
            c.Chains.Add($"[{k}:a]" + string.Join(",", f) + lbl);
            return lbl;
        }

        private static List<(long a, long b)> Subtract(List<(long a, long b)> ivs, long s, long e)
        {
            var r = new List<(long a, long b)>();
            foreach (var (a, b) in ivs)
            {
                if (e <= a || s >= b) { r.Add((a, b)); continue; }
                if (s > a) r.Add((a, s));
                if (e < b) r.Add((e, b));
            }
            return r;
        }

        // ───────────────────────────── probe ─────────────────────────────

        private static readonly ConcurrentDictionary<string, ProbeInfo> ProbeCache = new ConcurrentDictionary<string, ProbeInfo>(StringComparer.OrdinalIgnoreCase);

        private static ProbeInfo Probe(string path)
        {
            var fi = new FileInfo(path);
            string key = fi.FullName + "|" + fi.Length.ToString(Inv) + "|" + fi.LastWriteTimeUtc.Ticks.ToString(Inv);
            if (ProbeCache.TryGetValue(key, out var hit)) return hit;

            string exe = !string.IsNullOrEmpty(FfprobePath) ? FfprobePath! : "ffprobe";
            var psi = new ProcessStartInfo(exe,
                "-v error -show_entries stream=index,codec_type,width,height,channels:stream_side_data:stream_disposition=attached_pic:format=duration -of json " + Q(path))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            string json;
            using (var p = Process.Start(psi) ?? throw new InvalidOperationException("ffprobe did not start"))
            {
                var outT = p.StandardOutput.ReadToEndAsync();
                var errT = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(20000)) { KillQuietly(p); throw new TimeoutException("ffprobe timed out on " + path); }
                json = outT.Result;
                if (p.ExitCode != 0) throw new InvalidDataException($"cannot read {path}: {errT.Result.Trim()}");
            }
            var info = new ProbeInfo();
            var jo = JObject.Parse(json);
            if (jo["streams"] is JArray streams)
            {
                foreach (var s in streams.OfType<JObject>())
                {
                    string type = Str(s["codec_type"]) ?? "";
                    if (type == "audio")
                    {
                        if (!info.HasAudio) info.AudioChannels = (int)Num(s["channels"], 2);
                        info.HasAudio = true;
                    }
                    else if (type == "video" && !info.HasVideo && Num(s["disposition"]?["attached_pic"], 0) == 0)
                    {
                        info.HasVideo = true;
                        info.Width = (int)Num(s["width"], 0);
                        info.Height = (int)Num(s["height"], 0);
                        double rot = 0;
                        if (s["side_data_list"] is JArray sdl)
                            foreach (var sd in sdl.OfType<JObject>())
                            {
                                if (sd["rotation"] != null) rot = Num(sd["rotation"], 0);
                                if (sd["crop_left"] != null || sd["crop_top"] != null)
                                {
                                    // hardware encoders pad to alignment; ffmpeg (and players) show the cropped picture
                                    int cw = info.Width - (int)Num(sd["crop_left"], 0) - (int)Num(sd["crop_right"], 0);
                                    int ch = info.Height - (int)Num(sd["crop_top"], 0) - (int)Num(sd["crop_bottom"], 0);
                                    if (cw >= 2 && ch >= 2) { info.Width = cw; info.Height = ch; }
                                }
                            }
                        if (Math.Abs(Math.Abs(rot) % 180 - 90) < 1) (info.Width, info.Height) = (info.Height, info.Width);
                    }
                }
            }
            info.Duration = Num(jo["format"]?["duration"], 0);
            ProbeCache[key] = info;
            return info;
        }

        // ───────────────────────────── helpers ─────────────────────────────

        private static (long num, long den) FpsRational(double fps)
        {
            if (double.IsNaN(fps) || fps < 1) fps = 30;
            if (fps > 240) fps = 240;
            double r = Math.Round(fps);
            if (Math.Abs(fps - r) < 0.001) return ((long)r, 1);
            double ntsc = Math.Round(fps * 1.001);
            if (Math.Abs(fps - ntsc * 1000 / 1001) < 0.005) return ((long)ntsc * 1000, 1001);
            long n = (long)Math.Round(fps * 1000), d = 1000, gcd = Gcd(n, d);
            return (n / gcd, d / gcd);
        }

        private static long Gcd(long a, long b) { while (b != 0) (a, b) = (b, a % b); return Math.Abs(a); }

        private static string ParseColor(string s)
        {
            s = s.Trim().TrimStart('#');
            if (s.Length == 3) s = string.Concat(s.Select(ch => new string(ch, 2)));
            if (s.Length == 8) s = s.Substring(0, 6);
            if (s.Length != 6 || !s.All(Uri.IsHexDigit)) s = "000000";
            return "0x" + s.ToUpperInvariant();
        }

        private static int Even(double v) => Math.Max(0, (int)Math.Round(v / 2.0, MidpointRounding.AwayFromZero) * 2);

        private static double Num(JToken? t, double def)
        {
            if (t == null || t.Type == JTokenType.Null) return def;
            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float) { double v = t.Value<double>(); return double.IsFinite(v) ? v : def; }
            if (t.Type == JTokenType.Boolean) return t.Value<bool>() ? 1 : 0;
            return double.TryParse(t.ToString(), NumberStyles.Float, Inv, out double d) && double.IsFinite(d) ? d : def;
        }

        private static bool Bool(JToken? t, bool def)
        {
            if (t == null || t.Type == JTokenType.Null) return def;
            if (t.Type == JTokenType.Boolean) return t.Value<bool>();
            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float) return t.Value<double>() != 0;
            return bool.TryParse(t.ToString(), out bool b) ? b : def;
        }

        private static string? Str(JToken? t) => t == null || t.Type == JTokenType.Null ? null : t.ToString();

        private static string F(double v) => (Math.Abs(v) < 5e-7 ? 0 : v).ToString("0.######", Inv);

        private static string Q(string s) => "\"" + s + "\"";

        private static string SafeFull(string p) { try { return Path.GetFullPath(p); } catch { return p; } }

        private static void KillQuietly(Process p) { try { if (!p.HasExited) p.Kill(true); } catch { } }

        private static void TryDelete(string path)
        {
            for (int i = 0; i < 10; i++)
            {
                try { if (File.Exists(path)) File.Delete(path); return; }
                catch { Thread.Sleep(100); }
            }
        }
    }
}
