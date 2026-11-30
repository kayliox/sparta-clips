// GPU-safe mode: after a GPU fault, stay off the GPU video encoder until Windows restarts.
//
// 2026-11-30 (RX 7900 XTX, June 2026 AMD driver): once the driver had timed out, EVERY new AMF encoder session the app
// opened (each replay segment, each "av1 probe" test encode at app start, each recycle into a fresh process) set off
// another "AMD driver timeout" + a multi-second system freeze — and with Sparta Clips closed there were none. A Windows
// restart is what reliably resets the driver, so the fault is remembered on disk with its time and the mode lasts until
// the PC has booted after it. While active: recorders use the CPU (Media Foundation software H.264), AV1 uses the
// software encoder, and no hardware encoder is probed.
using System;
using System.IO;

namespace SpartaClips
{
    internal static class GpuSafeMode
    {
        private static string FilePath => Path.Combine(AppConfig.Dir, ".gpu-fault");
        private static bool? _cached; private static DateTime _cachedAt;

        private static DateTime BootTimeUtc => DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

        /// <summary>True when a GPU fault happened since Windows last started.</summary>
        public static bool Active
        {
            get
            {
                if (_cached is bool c && DateTime.UtcNow - _cachedAt < TimeSpan.FromSeconds(5)) return c;
                bool on = false;
                try
                {
                    if (File.Exists(FilePath))
                    {
                        var t = new DateTime(long.Parse(File.ReadAllText(FilePath).Trim()), DateTimeKind.Utc);
                        if (t > BootTimeUtc) on = true;
                        else { File.Delete(FilePath); DiagLog.Line("CLIP", "GPU-safe mode off: Windows restarted since the GPU fault — hardware encoding is back"); }
                    }
                }
                catch { }
                _cached = on; _cachedAt = DateTime.UtcNow;
                return on;
            }
        }

        /// <summary>Record a GPU fault (encoder failure/stall, memory runaway). Returns true when this turned the mode on.</summary>
        public static bool Enter(string why)
        {
            bool was = Active;
            try { Directory.CreateDirectory(AppConfig.Dir); File.WriteAllText(FilePath, DateTime.UtcNow.Ticks.ToString()); } catch { }
            _cached = true; _cachedAt = DateTime.UtcNow;
            if (!was) DiagLog.Line("CLIP", "GPU-safe mode ON (" + why + "): recording uses the CPU and no GPU encoder is touched until Windows restarts");
            return !was;
        }

        /// <summary>Encoder names that run on the GPU (never used, never probed while the mode is on).</summary>
        public static bool IsGpuEncoder(string enc) =>
            enc.EndsWith("_amf", StringComparison.OrdinalIgnoreCase) || enc.EndsWith("_nvenc", StringComparison.OrdinalIgnoreCase)
            || enc.EndsWith("_qsv", StringComparison.OrdinalIgnoreCase) || enc.EndsWith("_mf", StringComparison.OrdinalIgnoreCase);
    }
}
