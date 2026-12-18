// Editor captions: a captions track (docs/EDITOR_PROJECT.md, v2) -> an ASS script burned in by libass, and the
// layout of recognised words into caption items (after FilmCraft's caption_blocks).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    internal static class EditorCaptions
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>The caption style as the editor writes it (web/editor-preview.js drawCaptions + captionAsText):
        /// size and the background padding scale with the canvas's SHORT side, the outline with the font size, and
        /// the text block is centred vertically on pos (pos.x = its centre, or the box edge for left / right align,
        /// in a box 90 % of the canvas wide).</summary>
        internal sealed class Style
        {
            public string Font = "Segoe UI";
            /// <summary>Font size as a fraction of the canvas's short side.</summary>
            public double Size = 0.055;
            public string Color = "#ffffff";
            public bool Bold = true, Italic = false;
            public bool OutlineOn = true;
            public string OutlineColor = "#000000";
            /// <summary>Outline thickness as a fraction of the font size.</summary>
            public double OutlineWidth = 0.12;
            public bool BgOn = false;
            public string BgColor = "#000000";
            public double BgOpacity = 0.55;
            public double PosX = 0.5, PosY = 0.86;
            public string Align = "center";
            /// <summary>Colour of the word being spoken (cues with word timings), or null.</summary>
            public string? Highlight = "#ffd23f";
        }

        internal sealed class Cue
        {
            public double Start, Dur;
            public string Text = "";
            /// <summary>(t, d) cue-local, one per space-separated word of Text in order.</summary>
            public List<(double t, double d)> Words = new List<(double t, double d)>();
        }

        public static Style ParseStyle(JToken? t)
        {
            var s = new Style();
            if (t is not JObject o) return s;
            string? Str(JToken? x) => x?.Type == JTokenType.String ? (string?)x : null;
            string? font = Str(o["font"]);
            if (!string.IsNullOrWhiteSpace(font)) s.Font = font!.Replace(",", " ").Trim();
            double size = Num(o["size"], s.Size);
            if (size > 1) size /= 1080;   // a pixel size (on a 1080 px short side) also works
            s.Size = Math.Clamp(size, 0.005, 0.5);
            s.Color = Str(o["color"]) ?? s.Color;
            if (o["bold"]?.Type == JTokenType.Boolean) s.Bold = (bool)o["bold"]!;
            if (o["italic"]?.Type == JTokenType.Boolean) s.Italic = (bool)o["italic"]!;
            switch (o["outline"])
            {
                case JObject oo:
                    if (oo["on"]?.Type == JTokenType.Boolean) s.OutlineOn = (bool)oo["on"]!;
                    s.OutlineColor = Str(oo["color"]) ?? s.OutlineColor;
                    s.OutlineWidth = Math.Clamp(Num(oo["width"], s.OutlineWidth), 0, 1);
                    break;
                case JValue ov when ov.Type == JTokenType.Boolean: s.OutlineOn = (bool)ov; break;
                case JValue ov2 when ov2.Type == JTokenType.Null: s.OutlineOn = false; break;
            }
            switch (o["bg"])
            {
                case JObject bo:
                    s.BgOn = bo["on"]?.Type != JTokenType.Boolean || (bool)bo["on"]!;
                    s.BgColor = Str(bo["color"]) ?? s.BgColor;
                    s.BgOpacity = Math.Clamp(Num(bo["opacity"], s.BgOpacity), 0, 1);
                    break;
                case JValue bv when bv.Type == JTokenType.Boolean: s.BgOn = (bool)bv; break;
                case JValue bs when bs.Type == JTokenType.String && ((string)bs!).Trim().Length > 0: s.BgOn = true; s.BgColor = (string)bs!; break;
            }
            if (o["pos"] is JObject p) { s.PosX = Num(p["x"], s.PosX); s.PosY = Num(p["y"], s.PosY); }
            string al = (Str(o["align"]) ?? "center").Trim().ToLowerInvariant();
            s.Align = al is "left" or "right" ? al : "center";
            if (o.ContainsKey("highlight"))
            {
                var h = o["highlight"];
                s.Highlight = h?.Type == JTokenType.String && ((string)h!).Trim().Length > 0 ? (string)h! : null;
            }
            return s;
        }

        public static List<Cue> ParseCues(JToken? items)
        {
            var list = new List<Cue>();
            if (items is not JArray a) return list;
            foreach (var o in a.OfType<JObject>())
            {
                double st = Num(o["start"], double.NaN), d = Num(o["dur"], 0);
                string text = o["text"]?.Type == JTokenType.String ? (string)o["text"]! : "";
                if (!double.IsFinite(st) || d <= 0 || text.Trim().Length == 0) continue;
                var cue = new Cue { Start = st, Dur = d, Text = text };
                if (o["words"] is JArray wa)
                    foreach (var w in wa.OfType<JObject>()) cue.Words.Add((Num(w["t"], 0), Num(w["d"], 0.3) > 0 ? Num(w["d"], 0.3) : 0.3));
                if (st < 0)
                {
                    cue.Dur += st; cue.Start = 0;
                    for (int i = 0; i < cue.Words.Count; i++) cue.Words[i] = (cue.Words[i].t + st, cue.Words[i].d);
                    if (cue.Dur <= 0) continue;
                }
                list.Add(cue);
            }
            return list.OrderBy(q => q.Start).ToList();
        }

        /// <summary>The ASS script for a canvas of w x h: PlayRes = canvas, so 1 unit = 1 output pixel. The background
        /// box is its own layer under the text, so outline and box combine. A cue with word timings and a highlight
        /// colour is split at the word times, the spoken word coloured.</summary>
        public static string BuildAss(Style s, List<Cue> cues, int w, int h)
        {
            double unit = Math.Min(w, h);
            double sizePx = Math.Max(2, s.Size * unit);
            int size = Math.Max(2, (int)Math.Round(sizePx));
            double outline = s.OutlineOn ? Math.Round(s.OutlineWidth * sizePx, 1) : 0;
            double pad = s.BgOn ? 0.3 * sizePx : 0;
            string text = AssColor(s.Color, "#FFFFFF");
            string ol = AssColor(s.OutlineColor, "#000000");
            string bold = s.Bold ? "-1" : "0", italic = s.Italic ? "-1" : "0";
            var sb = new StringBuilder();
            sb.Append("[Script Info]\nScriptType: v4.00+\n");
            sb.Append($"PlayResX: {w}\nPlayResY: {h}\nWrapStyle: 0\nScaledBorderAndShadow: yes\nYCbCr Matrix: TV.709\n\n");
            sb.Append("[V4+ Styles]\nFormat: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n");
            // the text box is 90 % of the canvas wide around pos.x (like the editor), wrapped inside it
            double boxW = 0.9 * w, bx0 = s.PosX * w - boxW / 2;
            int mL = (int)Math.Round(Math.Max(0, w * 0.05 + pad)), mR = mL;
            sb.Append($"Style: Text,{s.Font},{size},{text},&H000000FF,{ol},&HFF000000,{bold},{italic},0,0,100,100,0,0,1,{outline.ToString(Inv)},0,5,{mL},{mR},0,1\n");
            if (s.BgOn)
            {
                string bg = AssColor(s.BgColor + ((int)Math.Round(s.BgOpacity * 255)).ToString("X2"), "#0000008C");
                sb.Append($"Style: Box,{s.Font},{size},&HFF000000,&HFF000000,{bg},&HFF000000,{bold},{italic},0,0,100,100,0,0,3,{F(Math.Max(1, pad))},0,5,{mL},{mR},0,1\n");
            }
            sb.Append("\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n");

            int an = s.Align == "left" ? 4 : s.Align == "right" ? 6 : 5;
            double px = s.Align == "left" ? bx0 + pad : s.Align == "right" ? bx0 + boxW - pad : s.PosX * w;
            double py = s.PosY * h;
            string pos = $"{{\\an{an}\\pos({F(px)},{F(py)})}}";
            string hiColor = s.Highlight != null ? Tag(AssColor(s.Highlight, "#FFD23F")) : "";
            foreach (var q in cues)
            {
                string st = Time(q.Start), en = Time(q.Start + q.Dur);
                if (s.BgOn) sb.Append($"Dialogue: 0,{st},{en},Box,,{mL},{mR},0,,{pos}{Escape(q.Text)}\n");
                if (s.Highlight == null || q.Words.Count == 0)
                {
                    sb.Append($"Dialogue: 1,{st},{en},Text,,{mL},{mR},0,,{pos}{Escape(q.Text)}\n");
                    continue;
                }
                // pieces between word boundaries; in each, the first word whose [t, t+d) holds it is coloured
                var cuts = new SortedSet<double> { 0, q.Dur };
                foreach (var (t, d) in q.Words) { cuts.Add(Math.Clamp(t, 0, q.Dur)); cuts.Add(Math.Clamp(t + d, 0, q.Dur)); }
                var pts = cuts.ToList();
                int prevHi = -2; double segStart = 0;
                for (int i = 0; i + 1 < pts.Count; i++)
                {
                    double mid = (pts[i] + pts[i + 1]) / 2;
                    int hi = q.Words.FindIndex(x => mid >= x.t && mid < x.t + x.d);
                    if (hi == prevHi) continue;
                    if (prevHi != -2) Emit(segStart, pts[i], prevHi);
                    prevHi = hi; segStart = pts[i];
                }
                if (prevHi != -2) Emit(segStart, q.Dur, prevHi);

                void Emit(double a, double b, int hi)
                {
                    string ea = Time(q.Start + a), eb = Time(q.Start + b);
                    if (ea == eb) return;
                    sb.Append($"Dialogue: 1,{ea},{eb},Text,,{mL},{mR},0,,{pos}{HighlightText(q.Text, hi, hiColor, Tag(text))}\n");
                }
            }
            return sb.ToString();
        }

        /// <summary>"&amp;HAABBGGRR" -> the "&amp;HBBGGRR&amp;" form of an override colour tag.</summary>
        private static string Tag(string assColor) => "&H" + assColor.Substring(assColor.Length - 6) + "&";

        /// <summary>The cue text with its hi-th space-separated word (counted over all lines, like the editor) in
        /// the highlight colour.</summary>
        private static string HighlightText(string textRaw, int hi, string hiColor, string baseColor)
        {
            if (hi < 0) return Escape(textRaw);
            var sb = new StringBuilder();
            int wi = 0;
            var paras = textRaw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            for (int p = 0; p < paras.Length; p++)
            {
                if (p > 0) sb.Append("\\N");
                var words = paras[p].Split(' ');
                for (int k = 0; k < words.Length; k++)
                {
                    if (k > 0) sb.Append(' ');
                    if (wi == hi) sb.Append("{\\1c").Append(hiColor).Append('}').Append(Escape(words[k])).Append("{\\1c").Append(baseColor).Append('}');
                    else sb.Append(Escape(words[k]));
                    wi++;
                }
            }
            return sb.ToString();
        }

        /// <summary>"#RGB", "#RRGGBB" or "#RRGGBBAA" (CSS order) -> ASS "&HAABBGGRR" (ASS alpha 00 = opaque).</summary>
        internal static string AssColor(string? css, string fallback)
        {
            string s = (css ?? "").Trim().TrimStart('#');
            if (s.Length == 3 || s.Length == 4) s = string.Concat(s.Select(ch => new string(ch, 2)));
            if ((s.Length != 6 && s.Length != 8) || !s.All(Uri.IsHexDigit)) return fallback == css ? "&H00FFFFFF" : AssColor(fallback, fallback);
            int r = Convert.ToInt32(s.Substring(0, 2), 16), g = Convert.ToInt32(s.Substring(2, 2), 16), b = Convert.ToInt32(s.Substring(4, 2), 16);
            int a = s.Length == 8 ? Convert.ToInt32(s.Substring(6, 2), 16) : 255;
            return $"&H{255 - a:X2}{b:X2}{g:X2}{r:X2}";
        }

        private static string Escape(string t)
        {
            var sb = new StringBuilder();
            foreach (char ch in t.Replace("\r\n", "\n").Replace('\r', '\n'))
            {
                switch (ch)
                {
                    case '\n': sb.Append("\\N"); break;
                    case '{': sb.Append("\\{"); break;
                    case '}': sb.Append("\\}"); break;
                    case '\\': sb.Append('∖'); break;   // a backslash would start \N / \h; show a look-alike
                    default: sb.Append(ch); break;
                }
            }
            return sb.ToString();
        }

        /// <summary>h:mm:ss.cc, floored to the centisecond: an event starting on a frame then covers that frame.</summary>
        private static string Time(double sec)
        {
            long cs = (long)Math.Floor(Math.Max(0, sec) * 100 + 1e-6);
            return $"{cs / 360000}:{cs / 6000 % 60:00}:{cs / 100 % 60:00}.{cs % 100:00}";
        }

        private static string F(double v) => v.ToString("0.##", Inv);

        private static double Num(JToken? t, double def)
        {
            if (t == null || t.Type == JTokenType.Null) return def;
            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float) { double v = t.Value<double>(); return double.IsFinite(v) ? v : def; }
            return double.TryParse(t.ToString(), NumberStyles.Float, Inv, out double d) && double.IsFinite(d) ? d : def;
        }

        // ───────────────────────────── words -> caption items ─────────────────────────────
        // Ported from FilmCraft (storytold/filmcraft, crates/edit/src/transcript.rs `caption_blocks`, MIT OR Apache-2.0;
        // see THIRD_PARTY.md), with Sparta Clips' limits: one line of at most 42 characters per item by default,
        // 1..6 s per item.

        internal sealed class Word
        {
            public double Start, End;
            public string Text = "";
        }

        internal sealed class Rules
        {
            public int MaxChars = 42;
            public int Lines = 1;
            public double MinDuration = 1.0, MaxDuration = 6.0, BreakPause = 1.0, Gap = 0;
        }

        internal sealed class Block
        {
            public double Start, End;
            public string Text = "";
            public int First, Count;   // word index range
        }

        /// <summary>Words fill lines of at most MaxChars (a longer single word gets its own line) and items of Lines
        /// lines; a new item starts at a pause of BreakPause, after MaxDuration, or after sentence-ending punctuation
        /// once the item is past half full. Items never overlap; a short one is extended (to MinDuration) into the
        /// silence after it, never over the next one.</summary>
        public static List<Block> Layout(IReadOnlyList<Word> words, Rules rules)
        {
            int maxChars = Math.Max(1, rules.MaxChars), maxLines = Math.Max(1, rules.Lines), cap = maxChars * maxLines;
            var groups = new List<(int a, int b)>();
            int a = 0;
            var lines = new List<int> { 0 };
            for (int i = 0; i < words.Count; i++)
            {
                int len = words[i].Text.Length;
                if (i > a)
                {
                    var prev = words[i - 1];
                    int cur = lines[^1];
                    bool fitsLine = cur + 1 + len <= maxChars;
                    bool fits = fitsLine || lines.Count < maxLines;
                    int used = lines.Sum() + lines.Count - 1;
                    bool sentenceEnd = prev.Text.Length > 0 && ".?!".IndexOf(prev.Text[^1]) >= 0 && used * 2 >= cap;
                    bool brk = !fits || words[i].Start - prev.End >= rules.BreakPause || words[i].End - words[a].Start > rules.MaxDuration || sentenceEnd;
                    if (brk) { groups.Add((a, i)); a = i; lines = new List<int> { len }; continue; }
                    if (fitsLine) lines[^1] += 1 + len; else lines.Add(len);
                }
                else lines = new List<int> { len };
            }
            if (a < words.Count) groups.Add((a, words.Count));

            var outp = new List<Block>();
            foreach (var (ga, gb) in groups)
            {
                var textLines = new List<StringBuilder> { new StringBuilder() };
                for (int i = ga; i < gb; i++)
                {
                    var l = textLines[^1];
                    string w = words[i].Text;
                    if (l.Length == 0) l.Append(w);
                    else if (l.Length + 1 + w.Length <= maxChars) l.Append(' ').Append(w);
                    else textLines.Add(new StringBuilder(w));
                }
                outp.Add(new Block
                {
                    Start = words[ga].Start, End = Math.Max(words[gb - 1].End, words[ga].Start + 0.05),
                    Text = string.Join("\n", textLines.Select(x => x.ToString())), First = ga, Count = gb - ga,
                });
            }
            for (int i = 0; i < outp.Count; i++)
            {
                if (i > 0)
                {
                    double minStart = outp[i - 1].End + rules.Gap;
                    if (outp[i].Start < minStart) { outp[i].Start = minStart; outp[i].End = Math.Max(outp[i].End, minStart + 0.05); }
                }
                var b = outp[i];
                if (b.End - b.Start < rules.MinDuration) b.End = b.Start + rules.MinDuration;
                if (b.End - b.Start > rules.MaxDuration) b.End = b.Start + rules.MaxDuration;
                if (i + 1 < outp.Count) b.End = Math.Max(b.Start + 0.05, Math.Min(b.End, outp[i + 1].Start - rules.Gap));
            }
            return outp;
        }
    }
}
