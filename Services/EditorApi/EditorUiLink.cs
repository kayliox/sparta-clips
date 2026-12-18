// The control API's line into the open editor window: fire-and-forget commands (seek, play, pause, open the editor)
// and request/reply calls (a preview snapshot) through window.onEditorRemote → BridgeApi.EditorRemoteReply.
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    internal static class EditorUiLink
    {
        /// <summary>Runs a script in the open window; set by the window's bridge, null while no window is open.</summary>
        public static Action<string>? Post;
        public static bool WindowOpen => Post != null;

        private static readonly ConcurrentDictionary<string, TaskCompletionSource<string>> Pending = new ConcurrentDictionary<string, TaskCompletionSource<string>>();
        private static int _seq;

        public static bool Send(JObject cmd)
        {
            var p = Post; if (p == null) return false;
            try { p("window.onEditorRemote && window.onEditorRemote(" + cmd.ToString(Formatting.None) + ")"); return true; } catch { return false; }
        }

        /// <summary>Ask the window and wait for its answer (JSON), or null when no window answers in time.</summary>
        public static async Task<string?> RequestAsync(JObject cmd, int timeoutMs)
        {
            var p = Post; if (p == null) return null;
            string id = "r" + Interlocked.Increment(ref _seq);
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            Pending[id] = tcs;
            cmd = (JObject)cmd.DeepClone(); cmd["reqId"] = id;
            try
            {
                p("window.onEditorRemote && window.onEditorRemote(" + cmd.ToString(Formatting.None) + ")");
                var done = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
                return done == tcs.Task ? tcs.Task.Result : null;
            }
            catch { return null; }
            finally { Pending.TryRemove(id, out _); }
        }

        public static void Reply(string id, string json)
        {
            if (Pending.TryRemove(id ?? "", out var tcs)) tcs.TrySetResult(json ?? "");
        }
    }
}
