// Editor render engine, sound: every source cut/levelled/faded/sped onto the timeline, music ducking under voices
// (offline analysis, after FilmCraft's Essential Sound ducking) and two-pass loudness levelling.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace SpartaClips
{
    internal static partial class EditorRender
    {
        private sealed class DuckDef
        {
            public bool On;
            public HashSet<string> By = new HashSet<string>(StringComparer.Ordinal) { "mic", "chat" };
            public double Db = -12, AttackS = 0.15, ReleaseS = 0.5, ThresholdDb = -40;
            public string Key => string.Join("+", By.OrderBy(s => s, StringComparer.Ordinal)) + "@" + ThresholdDb.ToString("0.##", Inv);
        }

        // ───────────────────────────── sources ─────────────────────────────

        /// <summary>Every sound of the project as mixer inputs. <paramref name="include"/> picks sources by kind
        /// ("game", "mic", "chat", "music"); <paramref name="duck"/> applies the music ducking curves.</summary>
        private static List<string> CollectSounds(Ctx c, Model m, Func<string, ItemDef, bool> include, bool duck)
        {
            var sounds = new List<string>();
            foreach (var it in m.Items.OrderBy(i => i.ListIndex))
            {
                if (it.Track.Muted || it.N < 1) continue;
                if (it.Kind == "video" && it.Map.MuteAll) continue;   // slower than MuteBelowSpeed: silent
                var fades = new List<string>();
                double len = c.Sec(it.N);
                if (it.FadeIn > 0) fades.Add($"afade=t=in:st=0:d={F(Math.Min(it.FadeIn, len))}");
                if (it.FadeOut > 0) { double fo = Math.Min(it.FadeOut, len); fades.Add($"afade=t=out:st={F(len - fo)}:d={F(fo)}"); }
                var head = m.Transitions.FirstOrDefault(t => t.B == it);
                if (head != null) fades.Add($"afade=t=in:st=0:d={F(c.Sec(head.Frames))}");
                foreach (var t in m.Transitions.Where(t => t.A == it))
                    fades.Add($"afade=t=out:st={F(c.Sec(t.Start - it.Sf))}:d={F(c.Sec(t.Frames))}");

                if (it.Kind == "audio")
                {
                    if (it.Vol <= 0 || !include("music", it)) continue;
                    var pr = Probe(it.Src);
                    if (!pr.HasAudio) { Log?.Invoke($"[editor] {it.Id}: no sound in {it.Src}, skipped"); continue; }
                    sounds.Add(AudioSource(c, it.Src, it.In, it, it.Vol, pr.AudioChannels, fades, duck ? it.DuckExpr : null));
                }
                else if (it.Kind == "video")
                {
                    if (include("game", it) && it.Game.On && it.Game.Vol > 0 && it.Probe != null && it.Probe.HasAudio)
                        sounds.Add(AudioSource(c, it.Src, it.In, it, it.Game.Vol, it.Probe.AudioChannels, fades, null));
                    foreach (var (side, kind) in new[] { (it.Mic, "mic"), (it.Chat, "chat") })
                    {
                        if (!include(kind, it)) continue;
                        if (!side.On || side.Vol <= 0 || string.IsNullOrWhiteSpace(side.Path)) continue;
                        if (!File.Exists(side.Path)) { Log?.Invoke($"[editor] {it.Id}: sidecar missing, skipped: {side.Path}"); continue; }
                        ProbeInfo spr;
                        try { spr = Probe(side.Path!); }
                        catch (Exception ex) { Log?.Invoke($"[editor] {it.Id}: sidecar unreadable, skipped: {ex.Message}"); continue; }
                        if (!spr.HasAudio) continue;
                        sounds.Add(AudioSource(c, side.Path!, it.In, it, side.Vol, spr.AudioChannels, fades, null));
                    }
                }
            }
            return sounds;
        }

        /// <summary>One sound source of an item: cut to the item, on the 48 kHz stereo clock, at the item's speed
        /// (pitch-preserving atempo; a ramp plays as constant-tempo segments), level, fades, ducking, delayed to its
        /// timeline position.</summary>
        private static string AudioSource(Ctx c, string path, double inPoint, ItemDef it, double vol, int channels, List<string> fades, string? duckExpr)
        {
            double len = c.Sec(it.N);
            bool sped = it.Kind == "video" && !it.Map.Identity;
            double srcLen = sped ? it.Map.Src(it.N) : len;
            int k = c.AddInput($"-vn -sn -dn -ss {F(inPoint)} -t {F(srcLen + 0.1)}", path);
            var f = new List<string> { $"aresample={AudioRate}:async=1:min_hard_comp=0.01:first_pts=0" };
            if (channels == 1) f.Add("pan=stereo|c0=c0|c1=c0");   // mono plays at full level on both sides (like the browser preview)
            f.Add($"aformat=sample_fmts=fltp:sample_rates={AudioRate}:channel_layouts=stereo");
            string head = $"[{k}:a]";
            if (sped && it.Map.Ramp != null)
            {
                head = RampAudio(c, it, head + string.Join(",", f));
                f.Clear();
                f.Add("anull");
            }
            else if (sped) f.AddRange(Atempo(it.Map.Speed));
            f.Add($"atrim=end_sample={(long)Math.Round(len * AudioRate)}");
            if (Math.Abs(vol - 1) > 1e-4) f.Add($"volume={F(vol)}");
            f.AddRange(fades);
            if (duckExpr != null) { f.Add("asetnsamples=n=480:p=0"); f.Add($"volume='{duckExpr}':eval=frame"); }
            long delay = (long)Math.Round(c.Sec(it.Sf) * AudioRate);
            if (delay > 0) f.Add($"adelay=delays={delay}S:all=1");
            string lbl = c.L("a");
            c.Chains.Add(head + string.Join(",", f) + lbl);
            return lbl;
        }

        /// <summary>atempo chain for a constant factor: atempo takes 0.5..2 per instance, so N instances share it
        /// (each v^(1/N)).</summary>
        private static List<string> Atempo(double v)
        {
            int n = Math.Max(1, (int)Math.Ceiling(Math.Abs(Math.Log2(v)) - 1e-9));
            double per = Math.Pow(v, 1.0 / n);
            return Enumerable.Range(0, n).Select(_ => $"atempo={F(per)}").ToList();
        }

        private const int RampJoinSamples = 720;      // 15 ms crossfade between ramp segments
        private const double RampStep = 0.03;         // a new segment when the speed moved 3 %
        private const int RampMinFrames = 3;

        /// <summary>A speed ramp's sound: the curve cut into stretches of near-constant speed, each time-stretched
        /// with a fixed atempo factor to EXACTLY its output length (so sound stays on the picture at every
        /// boundary), joined by 15 ms crossfades. Stretches slower than <see cref="MuteBelowSpeed"/> are silence.
        /// (atempo's own tempo command drops buffered sound on every change, so a commanded ramp drifts.)</summary>
        private static string RampAudio(Ctx c, ItemDef it, string source)
        {
            var m = it.Map;
            long n = it.N;
            var segs = new List<(long k0, long k1, bool mute)>();
            long s0 = 0;
            double v0 = m.SpeedAt(c.Sec(0));
            bool mute0 = v0 < MuteBelowSpeed;
            for (long k = 1; k <= n; k++)
            {
                if (k == n) { segs.Add((s0, n, mute0)); break; }
                double v = m.SpeedAt(c.Sec(k));
                bool mute = v < MuteBelowSpeed;
                bool cut = mute != mute0 || (Math.Abs(v - v0) > v0 * RampStep && k - s0 >= RampMinFrames);
                if (!cut) continue;
                segs.Add((s0, k, mute0));
                s0 = k; v0 = v; mute0 = mute;
            }
            // merge neighbours that ended up with the same factor (long constant parts)
            var merged = new List<(long k0, long k1, bool mute)>();
            foreach (var sg in segs)
            {
                if (merged.Count > 0)
                {
                    var last = merged[^1];
                    bool same = last.mute == sg.mute && (sg.mute || Math.Abs(Tempo(last) - Tempo(sg)) < Tempo(last) * 0.002);
                    if (same) { merged[^1] = (last.k0, sg.k1, sg.mute); continue; }
                }
                merged.Add(sg);
            }
            double Tempo((long k0, long k1, bool mute) sg) => (m.Src(sg.k1) - m.Src(sg.k0)) / c.Sec(sg.k1 - sg.k0);

            long Smp(long k) => (long)Math.Round(c.Sec(k) * AudioRate);
            var live = merged.Where(sg => !sg.mute).ToList();
            var outs = live.Select(_ => c.L("r")).ToList();
            if (live.Count == 1) c.Chains.Add(source + ",anull" + outs[0]);
            else if (live.Count > 1) c.Chains.Add(source + $",asplit={live.Count}" + string.Join("", outs));
            else c.Chains.Add(source + ",anullsink");

            var parts = new List<string>();
            int li = 0;
            for (int i = 0; i < merged.Count; i++)
            {
                var sg = merged[i];
                bool lastSeg = i == merged.Count - 1;
                long samples = Smp(sg.k1) - Smp(sg.k0) + (lastSeg ? 0 : RampJoinSamples);
                string lbl = c.L("r");
                if (sg.mute)
                    c.Chains.Add($"anullsrc=r={AudioRate}:cl=stereo,atrim=end_sample={samples}{lbl}");
                else
                {
                    double tempo = Math.Clamp(Tempo(sg), MinSpeed, MaxSpeed);
                    double a = m.Src(sg.k0), b = m.Src(sg.k1) + (lastSeg ? 0 : (double)RampJoinSamples / AudioRate * tempo) + 0.05;
                    var f = new List<string> { $"atrim=start={F(a)}:end={F(b)}", "asetpts=PTS-STARTPTS" };
                    if (Math.Abs(tempo - 1) > 1e-6) f.AddRange(Atempo(tempo));
                    f.Add($"apad=whole_len={samples}");
                    f.Add($"atrim=end_sample={samples}");
                    c.Chains.Add(outs[li++] + string.Join(",", f) + lbl);
                }
                parts.Add(lbl);
            }
            string cur = parts[0];
            for (int i = 1; i < parts.Count; i++)
            {
                string next = c.L("r");
                c.Chains.Add($"{cur}{parts[i]}acrossfade=ns={RampJoinSamples}:c1=tri:c2=tri{next}");
                cur = next;
            }
            return cur;
        }

        // ───────────────────────────── ducking ─────────────────────────────
        // Detection and the keyframe shape follow FilmCraft (storytold/filmcraft, crates/audio-dsp/src/ducking.rs and
        // crates/engine/src/essential_sound.rs, MIT OR Apache-2.0; see THIRD_PARTY.md): RMS level per 10 ms hop over a
        // 50 ms centred window, activity above a threshold with pauses under 0.25 s bridged and blips under 0.1 s
        // dropped, then a gain curve that ramps down BEFORE each region (offline lookahead) and back up after it.

        private const double DuckHop = 0.01;
        private const int DuckWindowHops = 5;
        private const double DuckMinOn = 0.1, DuckBridge = 0.25;
        private const int DuckRate = 8000;

        /// <summary>Gain expressions (volume filter, local item time t) for every music item with ducking on.</summary>
        private static void PrepareDucking(Model m, CancellationToken ct)
        {
            var music = m.Items.Where(i => i.Kind == "audio" && i.Duck != null && i.Duck.On && !i.Track.Muted && i.Vol > 0 && i.N > 0).ToList();
            if (music.Count == 0) return;
            var cache = new Dictionary<string, List<(double a, double b)>>(StringComparer.Ordinal);
            foreach (var it in music)
            {
                var d = it.Duck!;
                if (!cache.TryGetValue(d.Key, out var regions))
                {
                    regions = TriggerRegions(m, d, ct);
                    cache[d.Key] = regions;
                }
                double a0 = m.C.Sec(it.Sf), a1 = m.C.Sec(it.Ef);
                var kfs = DuckKeyframes(regions, a0, a1, 0, Math.Abs(d.Db), d.AttackS, d.ReleaseS);
                if (kfs.Count == 0) continue;
                var pts = kfs.Select(p => (p.t - a0, p.db)).ToList();
                it.DuckExpr = "pow(10,(" + Pwl("t", pts, false) + ")/20)";
                Log?.Invoke($"[editor] {it.Id}: ducked under {d.Key} in {regions.Count(r => r.b > a0 && r.a < a1)} region(s)");
            }
        }

        /// <summary>Where the trigger voices (the listed kinds, mixed as rendered) are active, in timeline seconds.</summary>
        private static List<(double a, double b)> TriggerRegions(Model m, DuckDef d, CancellationToken ct)
        {
            var c = m.NewCtx();
            var sounds = CollectSounds(c, m, (kind, _) => kind != "music" && d.By.Contains(kind), false);
            if (sounds.Count == 0) return new List<(double a, double b)>();
            string mix = sounds.Count == 1 ? sounds[0] + "anull," : string.Concat(sounds) + $"amix=inputs={sounds.Count}:normalize=0:duration=longest:dropout_transition=0,";
            c.Chains.Add($"{mix}aresample={DuckRate},aformat=sample_fmts=flt:sample_rates={DuckRate}:channel_layouts=stereo,apad=whole_len={(long)Math.Round(m.TotalSeconds * DuckRate)},atrim=end_sample={(long)Math.Round(m.TotalSeconds * DuckRate)}[aout]");
            int hop = (int)Math.Round(DuckRate * DuckHop);
            var power = new List<double>();
            double acc = 0; int inHop = 0;
            RunAnalysis(c, "-f f32le -", ct, stdout =>
            {
                var buf = new byte[8 * 4096];
                int have = 0, read;
                while ((read = stdout.Read(buf, have, buf.Length - have)) > 0)
                {
                    have += read;
                    int frames = have / 8, i = 0;
                    for (; i < frames; i++)
                    {
                        float l = BitConverter.ToSingle(buf, i * 8), r = BitConverter.ToSingle(buf, i * 8 + 4);
                        acc += 0.5 * ((double)l * l + (double)r * r);
                        if (++inHop == hop) { power.Add(acc / hop); acc = 0; inHop = 0; }
                    }
                    int rest = have - frames * 8;
                    if (rest > 0) Buffer.BlockCopy(buf, frames * 8, buf, 0, rest);
                    have = rest;
                }
            });
            if (inHop > 0) power.Add(acc / inHop);
            int h = DuckWindowHops / 2;
            var env = new double[power.Count];
            for (int k = 0; k < power.Count; k++)
            {
                int lo = Math.Max(0, k - h), hi = Math.Min(power.Count, k + h + 1);
                double s = 0; for (int j = lo; j < hi; j++) s += power[j];
                env[k] = Math.Max(-120, 10 * Math.Log10(Math.Max(s / (hi - lo), 1e-12)));
            }
            return Activity(env, DuckHop, d.ThresholdDb, DuckMinOn, DuckBridge);
        }

        /// <summary>Regions (start, end) where the envelope exceeds the threshold; gaps shorter than bridge merged
        /// first, then regions shorter than minOn dropped. Frame k covers [k·hop, (k+1)·hop).</summary>
        internal static List<(double a, double b)> Activity(double[] envDb, double hop, double thresholdDb, double minOn, double bridge)
        {
            var raw = new List<(double a, double b)>();
            int start = -1;
            for (int k = 0; k < envDb.Length; k++)
            {
                bool on = envDb[k] > thresholdDb;
                if (on && start < 0) start = k;
                else if (!on && start >= 0) { raw.Add((start * hop, k * hop)); start = -1; }
            }
            if (start >= 0) raw.Add((start * hop, envDb.Length * hop));
            var merged = new List<(double a, double b)>();
            foreach (var r in raw)
            {
                if (merged.Count > 0 && r.a - merged[^1].b < bridge - 1e-9) merged[^1] = (merged[^1].a, r.b);
                else merged.Add(r);
            }
            return merged.Where(r => r.b - r.a >= minOn - 1e-9).ToList();
        }

        /// <summary>Gain keyframes (time, dB) that duck by reduceDb under each region: from baseDb at a − attack down
        /// to baseDb − reduceDb at a, held to b, back up to baseDb at b + release. Regions whose ramps would overlap are
        /// merged (the level stays down between them). Clamped to [clipStart, clipEnd]; a ramp cut by an edge gets a
        /// keyframe at the edge with the ramp's value there. Strictly increasing times.</summary>
        internal static List<(double t, double db)> DuckKeyframes(List<(double a, double b)> regions, double clipStart, double clipEnd,
                                                                double baseDb, double reduceDb, double attack, double release)
        {
            attack = Math.Max(attack, 1e-3); release = Math.Max(release, 1e-3);
            double ducked = baseDb - Math.Abs(reduceDb);
            var sorted = regions.Where(r => r.b > r.a && r.b > clipStart && r.a < clipEnd).OrderBy(r => r.a).ToList();
            var groups = new List<(double a, double b)>();
            foreach (var r in sorted)
            {
                if (groups.Count > 0 && r.a - attack <= groups[^1].b + release) groups[^1] = (groups[^1].a, Math.Max(groups[^1].b, r.b));
                else groups.Add(r);
            }
            var outp = new List<(double t, double db)>();
            void Push(double t, double v)
            {
                if (t < clipStart || t > clipEnd) return;
                if (outp.Count > 0 && t <= outp[^1].t + 1e-9) outp[^1] = (outp[^1].t, v);
                else outp.Add((t, v));
            }
            double Down(double a, double t) => baseDb + (ducked - baseDb) * Math.Clamp((t - (a - attack)) / attack, 0, 1);
            double Up(double b, double t) => ducked + (baseDb - ducked) * Math.Clamp((t - b) / release, 0, 1);
            foreach (var (a, b) in groups)
            {
                if (a - attack >= clipStart) Push(a - attack, baseDb);
                else Push(clipStart, Down(a, clipStart));
                Push(Math.Max(a, clipStart), ducked);
                if (b < clipEnd)
                {
                    Push(b, ducked);
                    if (b + release <= clipEnd) Push(b + release, baseDb);
                    else Push(clipEnd, Up(b, clipEnd));
                }
                else Push(clipEnd, ducked);
            }
            return outp;
        }

        // ───────────────────────────── loudness ─────────────────────────────

        /// <summary>Gain (dB, before the limiter) that brings the finished mix to the target integrated loudness.
        /// Measure the mix as it would be rendered, set the gain, then re-measure through the limiter and refine (the
        /// limiter lowers loudness when it works), like FilmCraft's export loudness pass. The meter is ffmpeg's ebur128
        /// (loudnorm's own input_i reads up to 1.5 LU off on mixes that get loud at the end).</summary>
        private static double LoudnessGain(Model m, double target, CancellationToken ct)
        {
            double? i0 = MeasureIntegrated(m, 0, ct);
            if (i0 == null || i0 < -69) { Log?.Invoke("[editor] loudness: mix is silent, left as is"); return 0; }
            // the limiter after the gain eats some of it on peaky mixes, so the gain is refined on the real chain
            // (secant steps on the measured gain -> loudness curve)
            double gain = Math.Clamp(target - i0.Value, -40, 24), best = gain, bestErr = double.MaxValue;
            double prevGain = 0, prevGot = i0.Value;
            for (int pass = 0; pass < 4; pass++)
            {
                double? got = MeasureIntegrated(m, gain, ct);
                if (got == null) break;
                double err = target - got.Value;
                if (Math.Abs(err) < bestErr) { bestErr = Math.Abs(err); best = gain; }
                Log?.Invoke($"[editor] loudness: {i0.Value:0.0} LUFS -> gain {gain:+0.0;-0.0} dB -> {got.Value:0.0} LUFS");
                if (Math.Abs(err) <= 0.3) break;
                double slope = Math.Abs(gain - prevGain) > 0.01 ? (got.Value - prevGot) / (gain - prevGain) : 1;
                if (slope < 0.05) break;   // the limiter holds it: more gain changes nothing
                slope = Math.Clamp(slope, 0.2, 1.5);
                prevGain = gain; prevGot = got.Value;
                gain = Math.Clamp(gain + Math.Clamp(err / slope, -12, 12), -40, 40);
            }
            return best;
        }

        /// <summary>Integrated loudness (EBU R128, ffmpeg's ebur128 meter) of the finished mix at a gain.</summary>
        private static double? MeasureIntegrated(Model m, double gainDb, CancellationToken ct)
        {
            var c = m.NewCtx();
            var sounds = CollectSounds(c, m, (_, _) => true, true);
            if (sounds.Count == 0) return null;
            c.Chains.Add(MixChain(sounds, gainDb, m) + ",ebur128=framelog=quiet[aout]");
            string err = RunAnalysis(c, "-f null -", ct, null, "info");
            var mm = Regex.Match(err, @"Integrated loudness:\s*\r?\n\s*I:\s*(-?[0-9.]+|-inf)");
            if (!mm.Success) { Log?.Invoke("[editor] loudness: no measurement"); return null; }
            if (mm.Groups[1].Value == "-inf") return -70;
            return double.Parse(mm.Groups[1].Value, Inv);
        }

        /// <summary>Mixer + limiter + output format (no label): what the finished file carries.</summary>
        private static string MixChain(List<string> sounds, double gainDb, Model m)
        {
            string mix = sounds.Count == 1 ? sounds[0] + "anull," : string.Concat(sounds) + $"amix=inputs={sounds.Count}:normalize=0:duration=longest:dropout_transition=0,";
            string gain = Math.Abs(gainDb) > 0.005 ? $"volume={F(gainDb)}dB," : "";
            return $"{mix}{gain}alimiter=limit=0.95:level=0:latency=1,aresample={AudioRate},aformat=sample_fmts=fltp:sample_rates={AudioRate}:channel_layouts=stereo,apad=whole_len={m.TotalSamples},atrim=end_sample={m.TotalSamples}";
        }

        // ───────────────────────────── analysis runs ─────────────────────────────

        /// <summary>Runs an audio-only ffmpeg pass over a graph ending in [aout] (BelowNormal, killed on cancel).
        /// Returns stderr; stdout goes to <paramref name="readStdout"/> when given.</summary>
        private static string RunAnalysis(Ctx c, string output, CancellationToken ct, Action<Stream>? readStdout, string logLevel = "error")
        {
            ct.ThrowIfCancellationRequested();
            string graph = string.Join(";", c.Chains);
            string? script = null;
            try
            {
                string graphArg;
                if (graph.Length > ScriptThreshold)
                {
                    script = Path.Combine(Path.GetTempPath(), "sparta_editor_graph_" + Guid.NewGuid().ToString("N") + ".txt");
                    File.WriteAllText(script, graph, new UTF8Encoding(false));
                    graphArg = "-/filter_complex " + Q(script);
                }
                else graphArg = "-filter_complex " + Q(graph);
                string args = $"-hide_banner -nostdin -nostats -loglevel {logLevel} -y " + string.Join(" ", c.Inputs) + " " + graphArg + " -map \"[aout]\" " + output;
                var psi = new ProcessStartInfo(FfmpegExe(), args)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardErrorEncoding = Encoding.UTF8,
                };
                using var p = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg did not start");
                try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                using var reg = ct.Register(() => KillQuietly(p));
                var errT = p.StandardError.ReadToEndAsync();
                if (readStdout != null) readStdout(p.StandardOutput.BaseStream);
                else p.StandardOutput.BaseStream.CopyTo(Stream.Null);
                p.WaitForExit();
                string err = errT.Result;
                ct.ThrowIfCancellationRequested();
                if (p.ExitCode != 0) throw new InvalidOperationException("analysis pass failed: " + Tail(err));
                return err;
            }
            finally { if (script != null) TryDelete(script); }
        }

        private static string Tail(string s)
        {
            var lines = s.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            return string.Join(" | ", lines.Skip(Math.Max(0, lines.Count - 6)));
        }
    }
}
