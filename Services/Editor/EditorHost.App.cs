// Wires the editor back end's hooks to the app (left out of the editor test harness, which sets its own).
using System;

namespace SpartaClips
{
    internal static partial class EditorHost
    {
        static EditorHost()
        {
            EnsureFfmpeg = async (progress, ct) =>
            {
                if (!await Av1Transcoder.EnsureAsync((_, pct, _) => progress?.Report(Math.Clamp(pct / 100.0, 0, 1)))) return null;
                return Av1Transcoder.FfmpegPath;
            };
            EncoderWorks = Av1Transcoder.EncoderWorks;
            GpuSafe = () => GpuSafeMode.Active;
            Log = s => DiagLog.Line("EDITOR", s);
            EditorRender.Log ??= s => DiagLog.Line("EDITOR", s);
            EditorRender.GpuDecode = () => !GpuSafeMode.Active;
        }
    }
}
