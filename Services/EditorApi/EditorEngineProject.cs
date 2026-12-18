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
                if (type != "text") { items.Add(it); continue; }

                // text: one transparent picture per output canvas (the font size follows the canvas SHORT side, so a
                // 9:16 phone frame gets readable text); each copy is hidden in the other outputs
                var text = it["text"] as JObject ?? EditorOps.DefaultTextStyle();
                var outs = canvases.Where(cv => (bool?)it["variants"]?[cv.name]?["hidden"] != true).ToList();
                foreach (var (name, vw, vh) in outs)
                {
                    var copy = (JObject)it.DeepClone();
                    var box = (it["variants"]?[name]?["box"] as JObject) ?? (it["box"] as JObject) ?? Rect(0.1, 0.72, 0.8, 0.16);
                    int bw = Math.Max(2, (int)Math.Round(D(box["w"], 1) * vw)), bh = Math.Max(2, (int)Math.Round(D(box["h"], 1) * vh));
                    copy["type"] = "image"; copy["src"] = TextPng(projId, text, bw, bh, Math.Min(vw, vh));
                    copy["fit"] = "fill"; copy["crop"] = Rect(0, 0, 1, 1);
                    copy.Remove("text");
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
            using (var bmp = DrawText(text, bw, bh, unit)) bmp.Save(path + ".tmp", ImageFormat.Png);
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
            float lineH = (float)(size * D(t["lineHeight"], 1.15));
            var bgo = t["bg"] as JObject;
            bool bgOn = (bool?)bgo?["on"] == true;
            float pad = bgOn ? (float)(D(bgo!["pad"], 0.3) * size) : 0;
            float maxW = Math.Max(10, bw - pad * 2);

            using var font = new Font(fam, size, style, GraphicsUnit.Pixel);
            using var fmt = (StringFormat)StringFormat.GenericTypographic.Clone();
            fmt.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
            float Measure(string s) => s.Length == 0 ? 0 : g.MeasureString(s, font, PointF.Empty, fmt).Width;

            var lines = new List<string>();
            foreach (var para in value.Replace("\r", "").Split('\n'))
            {
                var words = para.Split(' ');
                string cur = "";
                foreach (var w in words)
                {
                    string tryS = cur.Length == 0 ? w : cur + " " + w;
                    if (cur.Length > 0 && Measure(tryS) > maxW) { lines.Add(cur); cur = w; }
                    else cur = tryS;
                }
                lines.Add(cur);
            }
            float totalH = lines.Count * lineH;
            string align = (string?)t["align"] ?? "center", valign = (string?)t["valign"] ?? "middle";
            float top = valign == "top" ? pad : valign == "bottom" ? bh - pad - totalH : (bh - totalH) / 2;
            var widths = lines.Select(Measure).ToList();
            float maxLine = widths.Count > 0 ? widths.Max() : 0;

            float X(float w) => align == "left" ? pad : align == "right" ? bw - pad - w : (bw - w) / 2;

            if (bgOn)
            {
                var col = ParseColor((string?)bgo!["color"] ?? "#000000", D(bgo["opacity"], 0.55));
                float r = (float)(D(bgo["radius"], 0.25) * size);
                float bx = X(maxLine) - pad, by = top - pad * 0.6f, bwid = maxLine + pad * 2, bhgt = totalH + pad * 1.2f;
                using var path = RoundRect(bx, by, bwid, bhgt, r);
                using var br = new SolidBrush(col);
                g.FillPath(br, path);
            }

            using var textPath = new GraphicsPath();
            float emSize = size;   // a bitmap Graphics draws in pixels
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].Length == 0) continue;
                float y = top + i * lineH + (lineH - size) / 2;
                textPath.AddString(lines[i], fam, (int)style, emSize, new PointF(X(widths[i]), y), fmt);
            }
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
            using (var fill = new SolidBrush(ParseColor((string?)t["color"] ?? "#ffffff", 1))) g.FillPath(fill, textPath);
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
