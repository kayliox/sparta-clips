// "Allow Claude to control the editor": a local MCP server (streamable HTTP, JSON responses) on 127.0.0.1 that edits
// the editor project through the same operations and undo stack as the window. OFF by default; the port and a random
// token are kept in %APPDATA%\SpartaClips\control.json; every request needs "Authorization: Bearer <token>".
// Tools and setup: docs/CONTROL_API.md.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    internal static class EditorControlServer
    {
        public static string ConfigPath => Path.Combine(AppConfig.Dir, "control.json");
        private const string Protocol = "2025-06-18";
        private static readonly string[] Protocols = { "2025-06-18", "2025-03-26", "2024-11-05" };
        private static readonly object Gate = new object();
        private static TcpListener? _listener;
        private static CancellationTokenSource? _cts;
        private static string _token = "";
        private static int _port;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static bool Running { get { lock (Gate) return _listener != null; } }

        /// <summary>{enabled, running, port, url, configPath}. The token itself stays in control.json.</summary>
        public static JObject Info()
        {
            lock (Gate) return new JObject
            {
                ["enabled"] = Enabled(), ["running"] = _listener != null, ["port"] = _port,
                ["url"] = _port > 0 ? "http://127.0.0.1:" + _port + "/mcp" : "", ["configPath"] = ConfigPath,
            };
        }

        private static bool Enabled()
        {
            try { var o = ReadConfig(); return (bool?)o["enabled"] == true; } catch { return false; }
        }
        private static JObject ReadConfig()
        {
            try { return File.Exists(ConfigPath) ? JObject.Parse(File.ReadAllText(ConfigPath)) : new JObject(); } catch { return new JObject(); }
        }

        /// <summary>Start at app start when the user switched it on earlier.</summary>
        public static void StartIfEnabled() { if (Enabled()) SetEnabled(true); }

        /// <summary>Switch the server on/off (persisted). Returns Info().</summary>
        public static JObject SetEnabled(bool on)
        {
            lock (Gate)
            {
                var cfg = ReadConfig();
                cfg["enabled"] = on;
                if (!on)
                {
                    StopLocked();
                    WriteConfig(cfg);
                    DiagLog.Line("EDITOR", "control API off");
                    return Info();
                }
                if (_listener != null) { WriteConfig(cfg); return Info(); }
                string token = (string?)cfg["token"] ?? "";
                if (token.Length < 32) token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                int want = (int?)cfg["port"] ?? 0;
                TcpListener? l = null;
                // keep last session's port when it is free, so a saved .mcp.json keeps working
                foreach (int port in want > 0 ? new[] { want, 0 } : new[] { 0 })
                {
                    try { l = new TcpListener(IPAddress.Loopback, port); l.Start(); break; }
                    catch { l = null; }
                }
                if (l == null) { DiagLog.Line("EDITOR", "control API: no port"); return Info(); }
                _listener = l; _token = token; _port = ((IPEndPoint)l.LocalEndpoint).Port;
                _cts = new CancellationTokenSource();
                cfg["token"] = token; cfg["port"] = _port; cfg["url"] = "http://127.0.0.1:" + _port + "/mcp";
                cfg["mcpJson"] = new JObject
                {
                    ["mcpServers"] = new JObject
                    {
                        ["sparta-clips"] = new JObject
                        {
                            ["type"] = "http", ["url"] = "http://127.0.0.1:" + _port + "/mcp",
                            ["headers"] = new JObject { ["Authorization"] = "Bearer " + token },
                        },
                    },
                };
                WriteConfig(cfg);
                var ct = _cts.Token; var lis = l;
                Task.Run(() => AcceptLoop(lis, ct));
                DiagLog.Line("EDITOR", "control API on 127.0.0.1:" + _port);
                return Info();
            }
        }

        public static void Stop() { lock (Gate) StopLocked(); }
        private static void StopLocked()
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            _listener = null; _cts = null;
        }

        private static void WriteConfig(JObject cfg)
        {
            try
            {
                Directory.CreateDirectory(AppConfig.Dir);
                File.WriteAllText(ConfigPath + ".tmp", cfg.ToString(Formatting.Indented));
                File.Move(ConfigPath + ".tmp", ConfigPath, true);
            }
            catch (Exception ex) { DiagLog.Line("EDITOR", "control.json write failed: " + ex.Message); }
        }

        // ───────────────────────────── HTTP ─────────────────────────────

        private static int _conns;
        private static async Task AcceptLoop(TcpListener l, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient c;
                try { c = await l.AcceptTcpClientAsync(ct); } catch { break; }
                if (Interlocked.Increment(ref _conns) > 16) { Interlocked.Decrement(ref _conns); c.Dispose(); continue; }
                _ = Task.Run(async () =>
                {
                    try { using (c) await Serve(c, ct); } catch { }
                    finally { Interlocked.Decrement(ref _conns); }
                });
            }
        }

        private sealed class Req { public string Method = "", Path = ""; public Dictionary<string, string> H = new(StringComparer.OrdinalIgnoreCase); public byte[] Body = Array.Empty<byte>(); }

        private static async Task Serve(TcpClient client, CancellationToken ct)
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            var buf = new MemoryStream();
            var tmp = new byte[16384];
            while (!ct.IsCancellationRequested)
            {
                // read one request (keep-alive: several per connection)
                Req? req;
                using (var rto = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    rto.CancelAfter(TimeSpan.FromMinutes(5));
                    req = await ReadRequest(stream, buf, tmp, rto.Token);
                }
                if (req == null) return;
                var (status, headers, body) = await Handle(req);
                var sb = new StringBuilder();
                sb.Append("HTTP/1.1 ").Append(status).Append(' ').Append(Reason(status)).Append("\r\n");
                foreach (var kv in headers) sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
                sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
                sb.Append("Connection: keep-alive\r\n\r\n");
                var head = Encoding.ASCII.GetBytes(sb.ToString());
                await stream.WriteAsync(head, ct);
                if (body.Length > 0) await stream.WriteAsync(body, ct);
                await stream.FlushAsync(ct);
                if (req.H.TryGetValue("Connection", out var conn) && conn.Equals("close", StringComparison.OrdinalIgnoreCase)) return;
            }
        }

        private static async Task<Req?> ReadRequest(NetworkStream s, MemoryStream buf, byte[] tmp, CancellationToken ct)
        {
            int headerEnd;
            while ((headerEnd = IndexOf(buf, "\r\n\r\n")) < 0)
            {
                if (buf.Length > 64 * 1024) return null;
                int n; try { n = await s.ReadAsync(tmp, ct); } catch { return null; }
                if (n <= 0) return null;
                buf.Write(tmp, 0, n);
            }
            var all = buf.ToArray();
            string head = Encoding.ASCII.GetString(all, 0, headerEnd);
            var lines = head.Split("\r\n");
            var first = lines[0].Split(' ');
            if (first.Length < 2) return null;
            var req = new Req { Method = first[0].ToUpperInvariant(), Path = first[1] };
            foreach (var line in lines.Skip(1)) { int c = line.IndexOf(':'); if (c > 0) req.H[line.Substring(0, c).Trim()] = line.Substring(c + 1).Trim(); }
            int bodyStart = headerEnd + 4;
            var rest = new MemoryStream(); rest.Write(all, bodyStart, all.Length - bodyStart);
            byte[] body;
            if (req.H.TryGetValue("Transfer-Encoding", out var te) && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            {
                var outMs = new MemoryStream();
                while (true)
                {
                    int le;
                    while ((le = IndexOf(rest, "\r\n")) < 0) { int n = await s.ReadAsync(tmp, ct); if (n <= 0) return null; rest.Write(tmp, 0, n); }
                    var ra = rest.ToArray();
                    int size = int.Parse(Encoding.ASCII.GetString(ra, 0, le).Split(';')[0].Trim(), NumberStyles.HexNumber, Inv);
                    while (rest.Length < le + 2 + size + 2) { int n = await s.ReadAsync(tmp, ct); if (n <= 0) return null; rest.Write(tmp, 0, n); }
                    ra = rest.ToArray();
                    outMs.Write(ra, le + 2, size);
                    var nr = new MemoryStream(); nr.Write(ra, le + 2 + size + 2, ra.Length - (le + 2 + size + 2)); rest = nr;
                    if (size == 0) break;
                    if (outMs.Length > 8 * 1024 * 1024) return null;
                }
                body = outMs.ToArray();
            }
            else
            {
                long len = req.H.TryGetValue("Content-Length", out var cl) && long.TryParse(cl, out var v) ? v : 0;
                if (len > 8 * 1024 * 1024) return null;
                while (rest.Length < len) { int n = await s.ReadAsync(tmp, ct); if (n <= 0) return null; rest.Write(tmp, 0, n); }
                var ra = rest.ToArray();
                body = ra.Take((int)len).ToArray();
                var nr = new MemoryStream(); nr.Write(ra, (int)len, ra.Length - (int)len); rest = nr;
            }
            req.Body = body;
            buf.SetLength(0); rest.Position = 0; rest.CopyTo(buf);
            return req;
        }

        private static int IndexOf(MemoryStream ms, string pat)
        {
            var a = ms.GetBuffer(); int len = (int)ms.Length; var p = Encoding.ASCII.GetBytes(pat);
            for (int i = 0; i + p.Length <= len; i++) { int k = 0; while (k < p.Length && a[i + k] == p[k]) k++; if (k == p.Length) return i; }
            return -1;
        }

        private static string Reason(int s) => s switch { 200 => "OK", 202 => "Accepted", 204 => "No Content", 400 => "Bad Request", 401 => "Unauthorized", 403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed", _ => "Error" };

        private static async Task<(int, Dictionary<string, string>, byte[])> Handle(Req req)
        {
            var hdr = new Dictionary<string, string> { ["Cache-Control"] = "no-store" };
            // a web page must not reach this server through the user's browser (DNS rebinding / CSRF)
            if (req.H.TryGetValue("Origin", out var origin) && origin.Length > 0 && origin != "null")
            {
                bool local = Uri.TryCreate(origin, UriKind.Absolute, out var ou) && (ou.Host == "127.0.0.1" || ou.Host == "localhost");
                if (!local) return (403, hdr, Text("forbidden origin"));
            }
            if (req.H.TryGetValue("Host", out var host) && !(host.StartsWith("127.0.0.1", StringComparison.Ordinal) || host.StartsWith("localhost", StringComparison.OrdinalIgnoreCase)))
                return (403, hdr, Text("forbidden host"));
            string path = req.Path.Split('?')[0];
            string? tok = null;
            if (req.H.TryGetValue("Authorization", out var auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) tok = auth.Substring(7).Trim();
            else if (req.H.TryGetValue("X-Sparta-Token", out var xt)) tok = xt.Trim();
            if (tok == null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(tok), Encoding.UTF8.GetBytes(_token)))
            {
                hdr["WWW-Authenticate"] = "Bearer";
                return (401, hdr, Text("a valid token is required (see %APPDATA%\\SpartaClips\\control.json)"));
            }
            if (path != "/mcp") return (404, hdr, Text("not found (the MCP endpoint is /mcp)"));
            if (req.Method == "GET") { hdr["Allow"] = "POST, DELETE"; return (405, hdr, Array.Empty<byte>()); }
            if (req.Method == "DELETE") return (200, hdr, Array.Empty<byte>());
            if (req.Method != "POST") { hdr["Allow"] = "POST, DELETE"; return (405, hdr, Array.Empty<byte>()); }

            JToken msg;
            try { msg = JToken.Parse(Encoding.UTF8.GetString(req.Body)); }
            catch { hdr["Content-Type"] = "application/json"; return (400, hdr, Json(RpcError(null, -32700, "parse error"))); }
            hdr["Content-Type"] = "application/json";
            hdr["Mcp-Session-Id"] = "sparta-" + _port;
            if (msg is JArray batch)
            {
                var outs = new JArray();
                foreach (var m in batch.OfType<JObject>()) { var r = await Rpc(m); if (r != null) outs.Add(r); }
                return outs.Count == 0 ? (202, hdr, Array.Empty<byte>()) : (200, hdr, Json(outs));
            }
            if (msg is not JObject one) return (400, hdr, Json(RpcError(null, -32600, "invalid request")));
            var res = await Rpc(one);
            return res == null ? (202, hdr, Array.Empty<byte>()) : (200, hdr, Json(res));
        }

        private static byte[] Text(string s) => Encoding.UTF8.GetBytes(s);
        private static byte[] Json(JToken t) => Encoding.UTF8.GetBytes(t.ToString(Formatting.None));
        private static JObject RpcError(JToken? id, int code, string msg) => new JObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JObject { ["code"] = code, ["message"] = msg } };

        // ───────────────────────────── JSON-RPC / MCP ─────────────────────────────

        private static async Task<JObject?> Rpc(JObject m)
        {
            var id = m["id"];
            string method = (string?)m["method"] ?? "";
            if (id == null || id.Type == JTokenType.Null) return null;   // a notification (initialized, cancelled, …)
            try
            {
                JToken result;
                switch (method)
                {
                    case "initialize":
                    {
                        string want = (string?)m["params"]?["protocolVersion"] ?? Protocol;
                        result = new JObject
                        {
                            ["protocolVersion"] = Protocols.Contains(want) ? want : Protocol,
                            ["capabilities"] = new JObject { ["tools"] = new JObject { ["listChanged"] = false } },
                            ["serverInfo"] = new JObject { ["name"] = "sparta-clips-editor", ["version"] = AppUpdater.VersionText(AppUpdater.Current) },
                            ["instructions"] = Instructions,
                        };
                        break;
                    }
                    case "ping": result = new JObject(); break;
                    case "tools/list": result = new JObject { ["tools"] = EditorControlTools.List() }; break;
                    case "tools/call":
                    {
                        string name = (string?)m["params"]?["name"] ?? "";
                        var args = m["params"]?["arguments"] as JObject ?? new JObject();
                        result = await EditorControlTools.Call(name, args);
                        break;
                    }
                    case "resources/list": result = new JObject { ["resources"] = new JArray() }; break;
                    case "prompts/list": result = new JObject { ["prompts"] = new JArray() }; break;
                    default: return RpcError(id, -32601, "method not found: " + method);
                }
                return new JObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };
            }
            catch (Exception ex) { return RpcError(id, -32603, ex.Message); }
        }

        private const string Instructions =
            "Sparta Clips editor. The project lives in the app; every change you make goes through apply_ops (one undo step " +
            "per call) and shows up live in the user's editor window. Times are seconds. Rectangles (box, crop) are fractions " +
            "0..1 of the canvas / source. Start with get_project and list_clips. Add a library clip with " +
            "{op:'add_item', item:{clip:'<name from list_clips>', track:'v1', start:0}}. Check your work with snapshot (PNG). " +
            "Export with export, then poll job_status.";
    }
}
