// Turns the editor's project (store format) into what the render engine takes (docs/EDITOR_PROJECT.md). ONE engine
// project carries every output: the engine applies the per-item variant overrides itself (variants.main / .phone), so
// a render job makes the PC and the phone version from the same JSON. What is left to do here: solo, the phone mode
// for full-frame clips (as variant overrides), text items as transparent PNGs (rendered by the editor window and
// uploaded; drawn here with GDI+ when the window never sent one, e.g. an API export with no window open; one picture
// per output canvas), an optional time range (snapshots, preview renders) and the output sizes / frame rate. Caption
// tracks go to the engine as they are (it burns them in with libass).
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    internal static class EditorEngineProject
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public sealed class Options
        {
            public int Height;            // main output height (0 = the canvas); width follows the aspect
            public int PhoneHeight;       // phone output height (0 = the phone canvas, 1080x1920)
            public double Fps;            // 0 = the canvas fps
            public double T0 = 0, T1 = 0; // range; T1 <= T0 = whole project
            public bool Phone;            // make sure the project has the phone output (export "also a phone version")
        }

        /// <summary>The (w, h) of a variant's canvas before output scaling.</summary>
        public static (int w, int h) VariantCanvas(JObject p, string variant)
        {
            var cv = p["canvas"] as JObject ?? new JObject();
            int w = (int)D(cv["w"], 1920), h = (int)D(cv["h"], 1080);
            if (variant != "main")
            {
                var v = (p["output"]?["variants"] as JArray)?.OfType<JObject>().FirstOrDefault(x => (string?)x["name"] == variant);
                w = (int)D(v?["canvas"]?["w"], variant == "phone" ? 1080 : w);
                h = (int)D(v?["canvas"]?["h"], variant == "phone" ? 1920 : h);
            }
            return (w & ~1, h & ~1);
        }

        public static JObject Build(JObject proj, Options o)
        {
            var p = (JObject)proj.DeepClone();
            if (o.Phone) EditorOps.EnsurePhoneVariant(new EditorProjectStore.OpCtx(p));
            string projId = (string?)p["id"] ?? "project";
            var (cw, ch) = VariantCanvas(p, "main");
            var (outW, outH) = Scaled(cw, ch, o.Height);
            double fps = o.Fps > 0 ? o.Fps : D(p["canvas"]?["fps"], 60);
            string bg = (string?)p["canvas"]?["bg"] ?? "#000000";

            // the outputs: main + every output variant, each with its own (scaled) canvas
            var variantsOut = new JArray();
            var canvases = new List<(string name, int w, int h)> { ("main", cw, ch) };
            foreach (var v in (p["output"]?["variants"] as JArray ?? new JArray()).OfType<JObject>())
            {
                string name = (string?)v["name"] ?? "";
                if (name.Length == 0 || name == "main") continue;
                var (vw, vh) = VariantCanvas(p, name);
                var (sw, sh) = Scaled(vw, vh, name == "phone" ? o.PhoneHeight : 0);
                variantsOut.Add(new JObject { ["name"] = name, ["canvas"] = new JObject { ["w"] = sw, ["h"] = sh } });
                canvases.Add((name, vw, vh));
            }
            bool hasPhone = canvases.Any(x => x.name == "phone");

            var tracksIn = (p["tracks"] as JArray ?? new JArray()).OfType<JObject>().ToList();
            bool anySolo = tracksIn.Any(t => (bool?)t["solo"] == true);
            var tracks = new JArray();
            foreach (var t in tracksIn)
            {
                string kind = (string?)t["kind"] ?? "video";
                var nt = (JObject)t.DeepClone();
                bool muted = (bool?)t["muted"] == true || (anySolo && (bool?)t["solo"] != true);
                nt["muted"] = muted;
                if (kind == "captions") nt["items"] = ShiftCues(t["items"] as JArray, o);
                tracks.Add(nt);
            }

            var items = new JArray();
            var outMode = ((string?)p["output"]?["phone"]?["mode"] ?? "crop").ToLowerInvariant();
            foreach (var src in (p["items"] as JArray ?? new JArray()).OfType<JObject>())
            {
                var it = (JObject)src.DeepClone();
                string type = ((string?)it["type"] ?? "video").ToLowerInvariant();
                // an animated GIF / WebP: its frames as a picture sequence, looping over the item's length
                if (type == "image" && it["seq"] == null && EditorAnim.MaybeAnimated((string?)it["src"]) && EditorAnim.Get((string)it["src"]!) is EditorAnim.Frames fr)
                {
                    it["seq"] = EditorAnim.Seq(fr, D(it["dur"], 0));
                    it["src"] = fr.Paths[0];
                }
                var phoneOv = it["variants"]?["phone"] as JObject;
                bool phoneHidden = (bool?)phoneOv?["hidden"] == true;
                bool hasPhoneGeom = phoneOv != null && (phoneOv["box"] != null || phoneOv["crop"] != null || phoneOv["fit"] != null);
                // the phone mode for full-frame pictures without their own phone layout, as phone overrides
                if (hasPhone && !phoneHidden && !hasPhoneGeom && (type == "video" || type == "image") && IsFull(it["box"]))
                {
                    if (outMode == "blur")
                    {
                        // the whole picture over a blurred, darkened cover copy of itself (the copy is phone-only)
                        var back = (JObject)it.DeepClone();
                        back["id"] = (string?)it["id"] + "_bg";
                        back["fit"] = "cover"; back["box"] = Rect(0, 0, 1, 1); back["blur"] = 40; back["opacity"] = 0.55;
                        back.Remove("trans"); back.Remove("kf");
                        back["audio"] = new JObject { ["game"] = new JObject { ["on"] = false }, ["mic"] = new JObject { ["on"] = false }, ["chat"] = new JObject { ["on"] = false } };
                        back["variants"] = new JObject { ["main"] = new JObject { ["hidden"] = true } };
                        items.Add(back);
                        SetVariant(it, "phone", "fit", "contain");
                    }
                    else SetVariant(it, "phone", "fit", "cover");
                }
                if (type != "text" && type != "shape") { items.Add(it); continue; }

                // text and shapes: one transparent picture per output canvas (the font size follows the canvas SHORT
                // side, so a 9:16 phone frame gets readable text); each copy is hidden in the other outputs. Text that
                // changes over time (counter, typewriter) and shapes that draw on become a picture sequence (seq).
                var text = it["text"] as JObject ?? EditorOps.DefaultTextStyle();
                var states = type == "shape" ? ShapeStates(it, fps) : TextStates(text, it, fps, p["markers"] as JArray);
                var outs = canvases.Where(cv => (bool?)it["variants"]?[cv.name]?["hidden"] != true).ToList();
                foreach (var (name, vw, vh) in outs)
                {
                    var copy = (JObject)it.DeepClone();
                    var box = (it["variants"]?[name]?["box"] as JObject) ?? (it["box"] as JObject) ?? Rect(0.1, 0.72, 0.8, 0.16);
                    int bw = Math.Max(2, (int)Math.Round(D(box["w"], 1) * vw)), bh = Math.Max(2, (int)Math.Round(D(box["h"], 1) * vh));
                    int unit = Math.Min(vw, vh);
                    copy["type"] = "image"; copy["src"] = TextPng(projId, states[0].style, bw, bh, unit);
                    if (states.Count > 1)
                        copy["seq"] = new JArray(states.Select(s => new JObject { ["t"] = Math.Round(s.t, 6), ["src"] = TextPng(projId, s.style, bw, bh, unit) }));
                    copy["fit"] = "fill"; copy["crop"] = Rect(0, 0, 1, 1);
                    copy.Remove("text"); copy.Remove("shape");
                    if (copy["anim"] is JObject an) foreach (var k in new[] { "in", "out" }) if ((string?)an[k]?["type"] == "typewriter") an.Remove(k);   // drawn into the pictures
                    if (outs.Count > 1)
                    {
                        copy["id"] = (string?)it["id"] + (name == "main" ? "" : "_" + name);
                        foreach (var other in canvases) if (other.name != name) SetVariant(copy, other.name, "hidden", true);
                    }
                    items.Add(copy);
                }
            }

            // time range: shift everything so t0 is second 0 (the engine cuts what starts before 0)
            if (o.T1 > o.T0)
                foreach (var it in items.OfType<JObject>()) it["start"] = Math.Round(D(it["start"], 0) - o.T0, 6);

            var outJ = new JObject
            {
                ["version"] = 2,
                ["canvas"] = new JObject { ["w"] = outW, ["h"] = outH, ["fps"] = fps, ["bg"] = bg },
                ["tracks"] = tracks,
                ["items"] = items,
            };
            if (o.T1 > o.T0) outJ["duration"] = Math.Round(o.T1 - o.T0, 6);
            var output = new JObject();
            // loudness is always passed through: the engine levels v2 projects when it is missing, so a range render
            // (preview) must carry the user's choice too
            output["loudness"] = p["output"]?["loudness"] is JObject loud ? loud.DeepClone() : new JObject { ["on"] = true, ["lufs"] = -14 };
            if (variantsOut.Count > 0) output["variants"] = variantsOut;
            outJ["output"] = output;
            if (p["markers"] is JArray mk) outJ["markers"] = mk.DeepClone();
            return outJ;
        }

        // ───────────────────────────── text and shapes over time ─────────────────────────────

        /// <summary>Most pictures one item turns into (longer counters show every other value).</summary>
        public const int MaxStates = 1200;

        /// <summary>The text style an item shows at item-local lt: the counter's value in the text, the typewriter's
        /// characters as "reveal" (mirror of editor-core.js FX.textAt, so the pictures' cache keys match).</summary>
        public static JObject TextAt(JObject text, JObject item, double lt, JArray? markers)
        {
            var o = (JObject)text.DeepClone();
            string value = EditorEffects.TextValue(text, lt, D(item["start"], 0), markers);
            o["value"] = value;
            o.Remove("counter");
            var st = EditorEffects.Anim(item["anim"] as JObject, lt, D(item["dur"], 0));
            if (st.Reveal < 1) o["reveal"] = EditorEffects.RevealCount(value, st.Reveal);
            return o;
        }

        /// <summary>The styles a text item goes through, sampled every frame (consecutive equal ones merged): (item-local
        /// start time, style). One entry when it never changes.</summary>
        public static List<(double t, JObject style)> TextStates(JObject text, JObject item, double fps, JArray? markers)
        {
            bool counter = text["counter"] is JObject cn && (bool?)cn["on"] != false;
            if (!counter && !EditorEffects.HasTypewriter(item["anim"] as JObject)) return new List<(double, JObject)> { (0, TextAt(text, item, 0, markers)) };
            return Sample(D(item["dur"], 0), fps, lt => TextAt(text, item, lt, markers));
        }

        /// <summary>The key object of a shape picture (the shape + its draw-on progress); TextKey / TextPng take it like a
        /// text style (the "__shape" field tells the drawing apart).</summary>
        public static JObject ShapeKey(JObject shape, double p)
        {
            var o = (JObject)shape.DeepClone();
            o.Remove("draw");
            o["__shape"] = 1; o["p"] = Math.Round(p, 5);
            return o;
        }
        public static List<(double t, JObject style)> ShapeStates(JObject item, double fps)
        {
            var shape = item["shape"] as JObject ?? new JObject { ["kind"] = "rect" };
            if ((bool?)shape["draw"]?["on"] != true) return new List<(double, JObject)> { (0, ShapeKey(shape, 1)) };
            return Sample(D(item["dur"], 0), fps, lt => ShapeKey(shape, EditorEffects.QuantProgress(EditorEffects.DrawProgress(shape, lt))));
        }

        private static List<(double t, JObject style)> Sample(double dur, double fps, Func<double, JObject> at)
        {
            var r = new List<(double t, JObject style)>();
            string last = "";
            long n = Math.Max(1, (long)Math.Ceiling(dur * fps - 1e-6));
            for (long k = 0; k < n; k++)
            {
                double lt = k / fps;
                var s = at(lt);
                var sb = new StringBuilder(); Canon(s, sb); string sig = sb.ToString();
                if (sig == last) continue;
                last = sig; r.Add((lt, s));
            }
            while (r.Count > MaxStates) r = r.Where((_, i) => i % 2 == 0 || i == r.Count - 1).ToList();
            return r;
        }

        private static (int w, int h) Scaled(int w, int h, int height)
        {
            int oh = height > 0 ? height : h;
            int ow = (int)Math.Round(oh * (double)w / h);
            return (Math.Max(2, ow & ~1), Math.Max(2, oh & ~1));
        }

        /// <summary>it.variants[variant][key] = value (creating the objects; never "x = p[k] ?? new" — see EditorOps.Child).</summary>
        private static void SetVariant(JObject it, string variant, string key, JToken value)
        {
            if (it["variants"] is not JObject vs) { vs = new JObject(); it["variants"] = vs; }
            if (vs[variant] is not JObject v) { v = new JObject(); vs[variant] = v; }
            v[key] = value;
        }

        private static JArray ShiftCues(JArray? cues, Options o)
        {
            var arr = cues != null ? (JArray)cues.DeepClone() : new JArray();
            if (o.T1 > o.T0) foreach (var c in arr.OfType<JObject>()) c["start"] = Math.Round(D(c["start"], 0) - o.T0, 6);
            return arr;
        }

        private static bool IsFull(JToken? box)
        {
            if (box is not JObject b) return true;
            return Math.Abs(D(b["x"], 0)) < 0.01 && Math.Abs(D(b["y"], 0)) < 0.01 && Math.Abs(D(b["w"], 1) - 1) < 0.01 && Math.Abs(D(b["h"], 1) - 1) < 0.01;
        }

        private static JObject Rect(double x, double y, double w, double h) => new JObject { ["x"] = x, ["y"] = y, ["w"] = w, ["h"] = h };
        private static double D(JToken? t, double def)
        {
            if (t == null || t.Type == JTokenType.Null) return def;
            if (t.Type == JTokenType.Integer || t.Type == JTokenType.Float) { double v = t.Value<double>(); return double.IsFinite(v) ? v : def; }
            return double.TryParse(t.ToString(), NumberStyles.Float, Inv, out var d) && double.IsFinite(d) ? d : def;
        }

        // ───────────────────────────── text PNGs ─────────────────────────────

        /// <summary>Cache key of a text picture: the style + its pixel box + the canvas short side (numbers normalised so
        /// the window's JSON and ours hash the same).</summary>
        public static string TextKey(JObject text, int bw, int bh, int unit)
        {
            var sb = new StringBuilder();
            Canon(text, sb);
            sb.Append('|').Append(bw).Append('x').Append(bh).Append('|').Append(unit);
            using var sha = SHA1.Create();
            return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()))).Substring(0, 20).ToLowerInvariant();
        }
        private static void Canon(JToken t, StringBuilder sb)
        {
            switch (t.Type)
            {
                case JTokenType.Object:
                    sb.Append('{');
                    foreach (var p in ((JObject)t).Properties().OrderBy(p => p.Name, StringComparer.Ordinal))
                    { sb.Append(JsonConvert.ToString(p.Name)).Append(':'); Canon(p.Value, sb); sb.Append(','); }
                    sb.Append('}'); break;
                case JTokenType.Array:
                    sb.Append('['); foreach (var x in (JArray)t) { Canon(x, sb); sb.Append(','); } sb.Append(']'); break;
                case JTokenType.Integer:
                case JTokenType.Float:
                    sb.Append(Math.Round(t.Value<double>(), 5).ToString("0.#####", Inv)); break;
                case JTokenType.Boolean: sb.Append((bool)t ? "true" : "false"); break;
                case JTokenType.Null: sb.Append("null"); break;
                default: sb.Append(JsonConvert.ToString(t.ToString())); break;
            }
        }

        public static string TextPngPath(string projectId, string key) => Path.Combine(EditorProjectStore.AssetsDir(projectId), "text_" + key + ".png");

        /// <summary>The window uploads the PNG it drew (the preview's exact look). Returns the stored path.</summary>
        public static string StoreUiPng(string projectId, JObject text, int bw, int bh, int unit, byte[] png)
        {
            string path = TextPngPath(projectId, TextKey(text, bw, bh, unit));
            if (!File.Exists(path)) { string tmp = path + ".tmp"; File.WriteAllBytes(tmp, png); File.Move(tmp, path, true); }
            return path;
        }

        /// <summary>Path of the text picture; drawn here (GDI+) when the window did not upload one.</summary>
        public static string TextPng(string projectId, JObject text, int bw, int bh, int unit)
        {
            string path = TextPngPath(projectId, TextKey(text, bw, bh, unit));
            if (File.Exists(path)) return path;
            using (var bmp = text["__shape"] != null ? DrawShape(text, bw, bh, unit) : DrawText(text, bw, bh, unit)) bmp.Save(path + ".tmp", ImageFormat.Png);
            File.Move(path + ".tmp", path, true);
            return path;
        }

        /// <summary>GDI+ version of the editor's canvas text drawing (web/editor.js drawTextBox): same layout rules —
        /// word wrap inside the box, line height, alignment, background box, shadow, outline, fill.</summary>
        public static Bitmap DrawText(JObject t, int bw, int bh, int unit)
        {
            var bmp = new Bitmap(Math.Max(2, bw), Math.Max(2, bh), PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bmp);
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            string value = (string?)t["value"] ?? "";
            float size = (float)Math.Max(4, D(t["size"], 0.075) * unit);
            var style = FontStyle.Regular;
            if ((bool?)t["bold"] == true) style |= FontStyle.Bold;
            if ((bool?)t["italic"] == true) style |= FontStyle.Italic;
            FontFamily fam;
            try { fam = new FontFamily((string?)t["font"] ?? "Segoe UI"); } catch { fam = FontFamily.GenericSansSerif; }
            if (!fam.IsStyleAvailable(style)) style = fam.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Regular;
            var subStyle = (style & FontStyle.Italic) != 0 && fam.IsStyleAvailable(FontStyle.Italic) ? FontStyle.Italic : FontStyle.Regular;
            if (!fam.IsStyleAvailable(subStyle)) subStyle = style;
            float lineH = (float)(size * D(t["lineHeight"], 1.15));
            // lower-third template: a smaller second block (sub) and an accent bar on the left
            string sub = (string?)t["sub"] ?? "", accent = (string?)t["accent"] ?? "";
            float subSize = (float)Math.Max(2, (t["subSize"] != null ? D(t["subSize"], 0.04) : D(t["size"], 0.075) * 0.55) * unit);
            float subLineH = (float)(subSize * D(t["lineHeight"], 1.15));
            var bgo = t["bg"] as JObject;
            bool bgOn = (bool?)bgo?["on"] == true;
            float pad = bgOn ? (float)(D(bgo!["pad"], 0.3) * size) : 0;
            float barW = accent.Length > 0 ? Math.Max(2, size * 0.14f) : 0, inset = accent.Length > 0 ? barW + size * 0.45f : 0;
            float maxW = Math.Max(10, bw - pad * 2 - inset);

            using var font = new Font(fam, size, style, GraphicsUnit.Pixel);
            using var subFont = new Font(fam, subSize, subStyle, GraphicsUnit.Pixel);
            using var fmt = (StringFormat)StringFormat.GenericTypographic.Clone();
            fmt.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
            float Measure(string s, Font f) => s.Length == 0 ? 0 : g.MeasureString(s, f, PointF.Empty, fmt).Width;
            List<(string s, bool wrap)> Wrap(string text, Font f)
            {
                var r = new List<(string s, bool wrap)>();
                foreach (var para in text.Replace("\r", "").Split('\n'))
                {
                    string cur = ""; bool any = false;
                    foreach (var w in para.Split(' '))
                    {
                        string tryS = any ? cur + " " + w : w;
                        if (any && Measure(tryS, f) > maxW) { r.Add((cur, true)); cur = w; }
                        else { cur = tryS; any = true; }
                    }
                    r.Add((cur, false));
                }
                return r;
            }
            var lines = Wrap(value, font);
            var subLines = sub.Length > 0 ? Wrap(sub, subFont) : new List<(string s, bool wrap)>();
            float totalH = lines.Count * lineH + subLines.Count * subLineH;
            string align = (string?)t["align"] ?? "center", valign = (string?)t["valign"] ?? "middle";
            float top = valign == "top" ? pad : valign == "bottom" ? bh - pad - totalH : (bh - totalH) / 2;
            var widths = lines.Select(l => Measure(l.s, font)).ToList();
            var subWidths = subLines.Select(l => Measure(l.s, subFont)).ToList();
            float maxLine = widths.Concat(subWidths).DefaultIfEmpty(0).Max();
            float blockW = maxLine + inset;
            float bx0 = align == "left" ? pad : align == "right" ? bw - pad - blockW : (bw - blockW) / 2;
            float X(float w) => bx0 + inset + (align == "left" ? 0 : align == "right" ? maxLine - w : (maxLine - w) / 2);

            if (bgOn && maxLine > 0)
            {
                var col = ParseColor((string?)bgo!["color"] ?? "#000000", D(bgo["opacity"], 0.55));
                float r = (float)(D(bgo["radius"], 0.25) * size);
                using var path = RoundRect(bx0 - pad, top - pad * 0.6f, blockW + pad * 2, totalH + pad * 1.2f, r);
                using var br = new SolidBrush(col);
                g.FillPath(br, path);
            }
            if (accent.Length > 0 && totalH > 0) { using var ab = new SolidBrush(ParseColor(accent, 1)); g.FillRectangle(ab, bx0, top, barW, totalH); }

            // typewriter: the first "reveal" characters (line breaks do not count, the space a wrap ate does)
            var shown = lines.Select(l => l.s.EnumerateRunes().Count()).ToList();
            if (t["reveal"] != null)
            {
                double left = Math.Max(0, D(t["reveal"], 0));
                for (int i = 0; i < lines.Count; i++) { int n = shown[i]; shown[i] = (int)Math.Min(n, left); left = Math.Max(0, left - n - (lines[i].wrap ? 1 : 0)); }
            }
            string Cut(int i) { var runes = lines[i].s.EnumerateRunes().ToList(); return shown[i] >= runes.Count ? lines[i].s : string.Concat(runes.Take(shown[i]).Select(r => r.ToString())); }

            using var textPath = new GraphicsPath();
            using var subPath = new GraphicsPath();
            float emSize = size;   // a bitmap Graphics draws in pixels
            for (int i = 0; i < lines.Count; i++)
            {
                string s = Cut(i);
                if (s.Length == 0) continue;
                float y = top + i * lineH + (lineH - size) / 2;
                textPath.AddString(s, fam, (int)style, emSize, new PointF(X(widths[i]), y), fmt);
            }
            for (int j = 0; j < subLines.Count; j++)
            {
                if (subLines[j].s.Length == 0) continue;
                float y = top + lines.Count * lineH + j * subLineH + (subLineH - subSize) / 2;
                subPath.AddString(subLines[j].s, fam, (int)subStyle, subSize, new PointF(X(subWidths[j]), y), fmt);
            }
            if (subPath.PointCount > 0) textPath.AddPath(subPath, false);   // GDI+ refuses an empty path ("Parameter is not valid")
            var sh = t["shadow"] as JObject;
            if ((bool?)sh?["on"] == true)
            {
                var col = ParseColor((string?)sh!["color"] ?? "#000000", D(sh["opacity"], 0.6));
                float dx = (float)(D(sh["x"], 0.03) * size), dy = (float)(D(sh["y"], 0.05) * size), blur = (float)(D(sh["blur"], 0.25) * size);
                // soft shadow: a few widened passes at low alpha stand in for the canvas blur
                int passes = Math.Clamp((int)(blur / 2), 1, 6);
                for (int k = passes; k >= 1; k--)
                {
                    using var m = new Matrix(); m.Translate(dx, dy);
                    using var sp = (GraphicsPath)textPath.Clone(); sp.Transform(m);
                    using var pen = new Pen(Color.FromArgb(Math.Max(1, col.A / (passes + 1)), col), blur * k / passes) { LineJoin = LineJoin.Round };
                    g.DrawPath(pen, sp);
                    using var b2 = new SolidBrush(Color.FromArgb(Math.Max(1, col.A / passes), col));
                    g.FillPath(b2, sp);
                }
            }
            var ol = t["outline"] as JObject;
            if ((bool?)ol?["on"] == true)
            {
                using var pen = new Pen(ParseColor((string?)ol!["color"] ?? "#000000", 1), (float)(D(ol["width"], 0.1) * size * 2)) { LineJoin = LineJoin.Round };
                g.DrawPath(pen, textPath);
            }
            if (subLines.Count == 0) { using var fill = new SolidBrush(ParseColor((string?)t["color"] ?? "#ffffff", 1)); g.FillPath(fill, textPath); }
            else
            {
                // the title in its colour, the sub lines in theirs (textPath holds both for the shadow and outline)
                using var titlePath = new GraphicsPath();
                for (int i = 0; i < lines.Count; i++)
                {
                    string s = Cut(i); if (s.Length == 0) continue;
                    titlePath.AddString(s, fam, (int)style, emSize, new PointF(X(widths[i]), top + i * lineH + (lineH - size) / 2), fmt);
                }
                using (var fill = new SolidBrush(ParseColor((string?)t["color"] ?? "#ffffff", 1))) g.FillPath(fill, titlePath);
                using (var fill2 = new SolidBrush(ParseColor((string?)t["subColor"] ?? "#d9d9de", 1))) g.FillPath(fill2, subPath);
            }
            return bmp;
        }

        /// <summary>GDI+ version of the editor's shape drawing (editor-preview.js E.drawShape): the outline from
        /// EditorEffects.Shape (cut to the draw-on progress "p"), fill first (fading in with the drawing), then the
        /// stroke with round joins and caps, then an arrow's head.</summary>
        public static Bitmap DrawShape(JObject s, int bw, int bh, int unit)
        {
            var bmp = new Bitmap(Math.Max(2, bw), Math.Max(2, bh), PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bmp);
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            double p = D(s["p"], 1);
            var geo = EditorEffects.Shape(s, bw, bh, unit, p);
            var fill = s["fill"] as JObject;
            if (geo.Closed && (bool?)fill?["on"] == true && p > 0)
            {
                var full = EditorEffects.Shape(s, bw, bh, unit, 1);
                using var fp = new GraphicsPath();
                fp.AddPolygon(full.Path.Select(q => new PointF((float)q.x, (float)q.y)).ToArray());
                using var br = new SolidBrush(ParseColor((string?)fill!["color"] ?? "#ffffff", D(fill["opacity"], 0.35) * Math.Min(1, p)));
                g.FillPath(br, fp);
            }
            var stroke = s["stroke"] as JObject;
            if (geo.Width > 0 && geo.Path.Count >= 2)
            {
                using var pen = new Pen(ParseColor((string?)stroke?["color"] ?? "#ffffff", 1), (float)geo.Width) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
                var pts = geo.Path.Select(q => new PointF((float)q.x, (float)q.y)).ToArray();
                if (geo.Closed && p >= 1) { using var gp = new GraphicsPath(); gp.AddPolygon(pts.Take(pts.Length - 1).ToArray()); g.DrawPath(pen, gp); }
                else g.DrawLines(pen, pts);
                if (geo.Head != null) g.DrawLines(pen, geo.Head.Select(q => new PointF((float)q.x, (float)q.y)).ToArray());
            }
            return bmp;
        }

        private static GraphicsPath RoundRect(float x, float y, float w, float h, float r)
        {
            var p = new GraphicsPath();
            r = Math.Max(0.5f, Math.Min(r, Math.Min(w, h) / 2));
            p.AddArc(x, y, r * 2, r * 2, 180, 90);
            p.AddArc(x + w - r * 2, y, r * 2, r * 2, 270, 90);
            p.AddArc(x + w - r * 2, y + h - r * 2, r * 2, r * 2, 0, 90);
            p.AddArc(x, y + h - r * 2, r * 2, r * 2, 90, 90);
            p.CloseFigure();
            return p;
        }

        private static Color ParseColor(string s, double alpha)
        {
            s = (s ?? "").Trim().TrimStart('#');
            if (s.Length == 3) s = string.Concat(s.Select(ch => new string(ch, 2)));
            int a = (int)Math.Round(Math.Clamp(alpha, 0, 1) * 255);
            if (s.Length >= 6 && int.TryParse(s.Substring(0, 6), NumberStyles.HexNumber, Inv, out int rgb))
                return Color.FromArgb(a, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);
            return Color.FromArgb(a, 255, 255, 255);
        }
    }
}
