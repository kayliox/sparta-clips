// The few app services the editor back end needs (ffmpeg, encoder checks, GPU-safe mode, logging), as hooks.
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SpartaClips
{
    /// <summary>Hooks into the rest of the app. EditorHost.App.cs wires them to ManagedTools / Av1Transcoder /
    /// GpuSafeMode / DiagLog; the editor's test harness sets its own. Keeping the editor services behind these makes
    /// them testable without the tray app.</summary>
    internal static partial class EditorHost
    {
        /// <summary>ffmpeg.exe, downloading it first when needed (progress 0..1). Null = not available.</summary>
        public static Func<IProgress<double>?, CancellationToken, Task<string?>> EnsureFfmpeg = (_, _) => Task.FromResult<string?>(null);

        /// <summary>True when ffmpeg lists the encoder and a tiny test encode worked (cached by the app).</summary>
        public static Func<string, bool> EncoderWorks = _ => false;

        /// <summary>True after a GPU fault since Windows started: no GPU encoder may be used.</summary>
        public static Func<bool> GpuSafe = () => true;

        public static Action<string> Log = _ => { };

        /// <summary>%APPDATA%\SpartaClips (settings, tools, the render queue).</summary>
        public static string AppDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SpartaClips");

        /// <summary>%LOCALAPPDATA%\SpartaClips (caches that may be thrown away).</summary>
        public static string LocalDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpartaClips");

        /// <summary>Runs the app wiring (EditorHost.App.cs's static constructor) if it has not run yet. Every editor
        /// service entry point calls it, so callers never have to.</summary>
        public static void Init() { }

        /// <summary>ffprobe.exe next to an ffmpeg.exe.</summary>
        public static string ProbeNextTo(string ffmpeg) => Path.Combine(Path.GetDirectoryName(ffmpeg) ?? ".", "ffprobe.exe");
    }
}
