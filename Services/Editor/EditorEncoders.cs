// Video encoder choice for editor renders: codec + quality -> the ffmpeg encoder arguments (GPU when it is safe).
using System;
using System.Collections.Generic;
using System.Linq;

namespace SpartaClips
{
    /// <summary>How a queued editor render is encoded.</summary>
    internal sealed class EditorEncodeOptions
    {
        /// <summary>"h264" (default), "hevc" or "av1".</summary>
        public string Codec = "h264";
        /// <summary>"high" (default), "normal" or "small".</summary>
        public string Quality = "high";
        /// <summary>Use the graphics card's encoder when one works and GPU-safe mode is off.</summary>
        public bool Gpu = true;
        /// <summary>Render the main version (the project canvas).</summary>
        public bool Main = true;
        /// <summary>Output variants to render as well (project output.variants[].name, e.g. "phone"). Each goes to
        /// "&lt;name&gt;.&lt;variant&gt;&lt;ext&gt;" next to the main output.</summary>
        public List<string> Variants = new List<string>();

        public EditorEncodeOptions Clone() => new EditorEncodeOptions { Codec = Codec, Quality = Quality, Gpu = Gpu, Main = Main, Variants = Variants.ToList() };
    }

    internal static class EditorEncoders
    {
        private static readonly Dictionary<string, string[]> Hardware = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["h264"] = new[] { "h264_amf", "h264_nvenc", "h264_qsv" },
            ["hevc"] = new[] { "hevc_amf", "hevc_nvenc", "hevc_qsv" },
            ["av1"] = new[] { "av1_amf", "av1_nvenc", "av1_qsv" },
        };

        public static string NormCodec(string? c)
        {
            c = (c ?? "").Trim().ToLowerInvariant();
            return c is "hevc" or "h265" ? "hevc" : c == "av1" ? "av1" : "h264";
        }

        /// <summary>The GPU encoder that would be used for the options, or null (CPU).</summary>
        public static string? GpuEncoder(EditorEncodeOptions o)
        {
            if (!o.Gpu || EditorHost.GpuSafe()) return null;
            return Hardware[NormCodec(o.Codec)].FirstOrDefault(e => EditorHost.EncoderWorks(e));
        }

        /// <summary>Encoder arguments for EditorRender (no -vf / -g / -pix_fmt: the render adds those).
        /// <paramref name="gpu"/> tells whether a GPU encoder was picked (a failed GPU render is retried on the CPU).</summary>
        public static string VideoArgs(EditorEncodeOptions o, string container, out bool gpu)
        {
            string codec = NormCodec(o.Codec);
            string q = (o.Quality ?? "").ToLowerInvariant();
            int step = q == "small" ? 2 : q == "normal" ? 1 : 0;   // each step = a bit smaller file
            string? hw = GpuEncoder(o);
            gpu = hw != null;
            string args = (hw ?? "") switch
            {
                "h264_amf"   => $"-c:v h264_amf -quality quality -rc cqp -qp_i {18 + 3 * step} -qp_p {20 + 3 * step} -qp_b {22 + 3 * step}",
                "h264_nvenc" => $"-c:v h264_nvenc -preset p5 -rc vbr -cq {19 + 3 * step} -b:v 0",
                "h264_qsv"   => $"-c:v h264_qsv -preset medium -global_quality {19 + 3 * step}",
                "hevc_amf"   => $"-c:v hevc_amf -quality quality -rc cqp -qp_i {20 + 3 * step} -qp_p {22 + 3 * step}",
                "hevc_nvenc" => $"-c:v hevc_nvenc -preset p5 -rc vbr -cq {22 + 3 * step} -b:v 0",
                "hevc_qsv"   => $"-c:v hevc_qsv -preset medium -global_quality {22 + 3 * step}",
                "av1_amf"    => $"-c:v av1_amf -quality quality -rc cqp -qp_i {90 + 20 * step} -qp_p {100 + 20 * step}",
                "av1_nvenc"  => $"-c:v av1_nvenc -preset p5 -rc vbr -cq {26 + 4 * step} -b:v 0",
                "av1_qsv"    => $"-c:v av1_qsv -preset medium -global_quality {26 + 4 * step}",
                _ => codec switch
                {
                    "hevc" => $"-c:v libx265 -preset faster -crf {22 + 3 * step} -x265-params log-level=error",
                    "av1"  => $"-c:v libsvtav1 -preset 8 -crf {30 + 5 * step}",
                    _      => $"-c:v libx264 -preset {(step == 0 ? "medium" : "veryfast")} -crf {18 + 3 * step}",
                },
            };
            if (codec == "hevc" && container != "mkv") args += " -tag:v hvc1";   // Apple players open HEVC in MP4/MOV only as hvc1
            return args;
        }

        /// <summary>"mp4" | "mov" | "mkv" from an output path.</summary>
        public static string ContainerOf(string path)
        {
            string e = System.IO.Path.GetExtension(path).ToLowerInvariant();
            return e == ".mkv" ? "mkv" : e == ".mov" ? "mov" : "mp4";
        }
    }
}
