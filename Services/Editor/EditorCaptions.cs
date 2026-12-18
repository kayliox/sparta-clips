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

        /// <summary>Sizes in the style are pixels on a frame whose SHORT side is 1080 px; they scale with the canvas
        /// (3440x1440 x1.33, 1920x1080 x1, 1080x1920 x1, 1080x1080 x1).</summary>
        public const double ReferenceShortSide = 1080;

        internal sealed class Style
        {
            public string Font = "Arial";
            public double Size = 54;
            public string Color = "#FFFFFF";
            public double Outline = 0;
            public string OutlineColor = "#000000";
            public string? Bg = "#000000BF";
            public double PosX = 0.5, PosY = 0.92;
            public string Align = "center";
            public bool Bold = true, Italic = false;
        }

        internal sealed class Cue
        {
            public double Start, Dur;
            public string Text = "";
        }

        public static Style ParseStyle(JToken? t)
        {
            var s = new Style();
            if (t is not JObject o) return s;
            string? font = o["font"]?.Type == JTokenType.String ? (string?)o["font"] : null;
            if (!string.IsNullOrWhiteSpace(font)) s.Font = font!.Replace(",", " ").Trim();
            s.Size = Math.Clamp(Num(o["size"], s.Size), 4, 400);
            if (o["color"]?.Type == JTokenType.String) s.Color = (string)o["color"]!;
            switch (o["outline"])
            {
                case JObject oo:
                    s.Outline = Math.Clamp(Num(oo["w"] ?? oo["width"], 2), 0, 40);
                    if (oo["color"]?.Type == JTokenType.String) s.OutlineColor = (string)oo["color"]!;
                    break;
                case JValue ov when ov.Type == JTokenType.Boolean:
                    s.Outline = (bool)ov ? 3 : 0;
                    break;
                case JValue ov2 when ov2.Type is JTokenType.Integer or JTokenType.Float:
                    s.Outline = Math.Clamp((double)ov2, 0, 40);
                    break;
            }
            if (o["outlineColor"]?.Type == JTokenType.String) s.OutlineColor = (string)o["outlineColor"]!;
            var bg = o["bg"];
            if (bg != null)
            {
                if (bg.Type == JTokenType.Null || (bg.Type == JTokenType.Boolean && !(bool)bg) || (bg.Type == JTokenType.String && ((string)bg!).Trim().Length == 0)) s.Bg = null;
                else if (bg.Type == JTokenType.String) s.Bg = (string)bg!;
            }
            if (o["pos"] is JObject p) { s.PosX = Num(p["x"], s.PosX); s.PosY = Num(p["y"], s.PosY); }
            string al = ((o["align"]?.Type == JTokenType.String ? (string?)o["align"] : null) ?? "center").Trim().ToLowerInvariant();
            s.Align = al is "left" or "right" ? al : "center";
            if (o["bold"] != null && o["bold"]!.Type == JTokenType.Boolean) s.Bold = (bool)o["bold"]!;
            if (o["italic"] != null && o["italic"]!.Type == JTokenType.Boolean) s.Italic = (bool)o["italic"]!;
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
                if (st < 0) { d += st; st = 0; if (d <= 0) continue; }
                list.Add(new Cue { Start = st, Dur = d, Text = text });
            }
            return list.OrderBy(q => q.Start).ToList();
        }

        /// <summary>The ASS script for a canvas of w x h: PlayRes = canvas, so 1 unit = 1 output pixel. Each cue is
        /// anchored at pos by its BOTTOM edge (left / centre / right per align). A background box is a separate layer
        /// under the text, so outline and box combine. Long lines wrap inside the frame.</summary>
        public static string BuildAss(Style s, List<Cue> cues, int w, int h)
        {
            double k = Math.Min(w, h) / ReferenceShortSide;
            int size = Math.Max(1, (int)Math.Round(s.Size * k));
            double outline = Math.Round(s.Outline * k, 1);
            int pad = Math.Max(2, (int)Math.Round(size * 0.2));
            string text = AssColor(s.Color, "#FFFFFF");
            string ol = AssColor(s.OutlineColor, "#000000");
            string bold = s.Bold ? "-1" : "0", italic = s.Italic ? "-1" : "0";
            var sb = new StringBuilder();
            sb.Append("[Script Info]\nScriptType: v4.00+\n");
            sb.Append($"PlayResX: {w}\nPlayResY: {h}\nWrapStyle: 0\nScaledBorderAndShadow: yes\nYCbCr Matrix: TV.709\n\n");
            sb.Append("[V4+ Styles]\nFormat: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n");
            int margin = (int)Math.Round(w * 0.03);
            sb.Append($"Style: Text,{s.Font},{size},{text},&H000000FF,{ol},&HFF000000,{bold},{italic},0,0,100,100,0,0,1,{outline.ToString(Inv)},0,2,{margin},{margin},0,1\n");
            if (s.Bg != null)
                sb.Append($"Style: Box,{s.Font},{size},&HFF000000,&HFF000000,{AssColor(s.Bg, "#000000BF")},&HFF000000,{bold},{italic},0,0,100,100,0,0,3,{pad},0,2,{margin},{margin},0,1\n");
            sb.Append("\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n");

            int an = s.Align == "left" ? 1 : s.Align == "right" ? 3 : 2;
            double px = s.PosX * w, py = s.PosY * h;
            // wrap width that keeps the text inside the frame from this anchor
            int mL, mR;
            if (s.Align == "left") { mL = Math.Clamp((int)Math.Round(px), margin, w - margin - w / 5); mR = margin; }
            else if (s.Align == "right") { mR = Math.Clamp((int)Math.Round(w - px), margin, w - margin - w / 5); mL = margin; }
            else
            {
                double half = Math.Min(px, w - px) - margin;
                if (half < w * 0.1) { mL = margin; mR = margin; }
                else { mL = (int)Math.Round(px - half); mR = (int)Math.Round(w - px - half); }
            }
            string pos = $"{{\\an{an}\\pos({F(px)},{F(py)})}}";
            foreach (var q in cues)
            {
                string body = pos + Escape(q.Text);
                string st = Time(q.Start), en = Time(q.Start + q.Dur);
                if (s.Bg != null) sb.Append($"Dialogue: 0,{st},{en},Box,,{mL},{mR},0,,{body}\n");
                sb.Append($"Dialogue: 1,{st},{en},Text,,{mL},{mR},0,,{body}\n");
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
                if (i + 1 < outp.Count) b.End = Math.Max(b.Start + 0.05, Math.Min(b.End, outp[i + 1].Start - rules.Gap));
            }
            return outp;
        }
    }
}
