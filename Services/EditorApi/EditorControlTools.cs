// The MCP tools of the editor control API (EditorControlServer). Each tool works on EditorProjectStore / EditorJobs,
// exactly like the editor window does. Reference: docs/CONTROL_API.md, ops: docs/EDITOR_OPS.md.
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SpartaClips
{
    internal static class EditorControlTools
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private const string OpsHelp =
            "ops: array of operations applied as ONE undo step (all or nothing). Times in seconds, rects {x,y,w,h} as 0..1 fractions. " +
            "add_track {track:{kind:'video'|'audio'|'captions', name?}, index?} | update_track {id, set:{name, muted, hidden, solo, locked}} | delete_track {id} | move_track {id, index} | " +
            "add_item {item:{type:'video'|'image'|'text'|'shape'|'region'|'audio', clip?:'<library clip name>' or src:'<path>', track, start, dur?, in?, ...}} | " +
            "update_item {id, set:{...any item field; null removes}} | move_item {id, start?, track?} | trim_item {id, edge:'start'|'end', t} | split_item {id, t} | " +
            "delete_items {ids} | duplicate_items {ids, offset?, track?} | set_transition {id, type:'fade'|'fadeblack'|'fadewhite'|'wipeleft'|'wiperight'|'wipeup'|'wipedown'|'slideleft'|'slideright'|'slideup'|'slidedown'|'circleopen'|'circleclose'|'dissolve'|'zoomin'|'flash'|'glitch'|'whippan'|'none', dur} | " +
            "freeze_frame {id, t, hold?, ripple?:'track'|'all'} | add_lower_third {title, sub?, start, dur?, track?, accent?} | set_look {id|ids, look:'vivid'|'cinematic'|'warm'|'cold'|'bw'|'none'} | " +
            "layout {ids, preset:'full'|'left'|'right'|'top'|'bottom'|'side'|'stack'|'grid'|'pip-tl'|'pip-tr'|'pip-bl'|'pip-br'|'center', variant?:'phone'} | " +
            "set_crop {id|ids|src, crop:{x,y,w,h}, fit?:'cover'|'contain', phone?:bool} (src = every clip of that file; detect_bars gives the crop that removes black bars) | " +
            "set_canvas {preset:'21:9'|'16:9'|'4:3'|'9:16'|'1:1', h?, fps?, bg?} | set_project {set:{name, output:{loudness:{on,lufs}, phone:{mode:'crop'|'blur'}}}} | " +
            "add_marker {t, label?, color?} | update_marker {id, set} | delete_marker {id} | " +
            "set_keyframe {id, prop:'box'|'crop'|'opacity', t (item-local), value?, ease?:'linear'|'in'|'out'|'inout'|'hold'} | delete_keyframe {id, prop, t?} | " +
            "phone_layout {id, split?, top?:{x,y,w}, bottom?:{x,y,w}} | add_caption {start, dur, text, track?} | set_captions {items:[{start,dur,text,words?}], style?, track?}. " +
            "Item fields: crop (part of the source), box (place on the canvas), fit 'contain'|'cover'|'fill', opacity, fadeIn, fadeOut, speed (0.1-4), " +
            "ramp [{t,v,ease}], kf {box|crop:[{t,x,y,w,h,ease}], opacity:[{t,v,ease}]}, variants {phone:{box,crop,hidden}}, " +
            "audio {game|mic|chat:{on, vol}} on video items, vol/fadeIn/fadeOut/duck {on, by:['mic','chat','game'], db, attack, release} on audio items, " +
            "text {value, font, size (fraction of the canvas short side), bold, italic, color, align, valign, outline:{on,color,width}, shadow:{on,...}, bg:{on,color,opacity}, " +
            "sub, subSize, subColor, accent (lower third), counter:{on, mode:'markers'|'keys', from, step, decimals, keys:[{t,v,ease}]} (the value replaces {n})} on text items. " +
            "Effects: anim {in|out:{type:'fade'|'pop'|'scale'|'slideleft'|'slideright'|'slideup'|'slidedown'|'bounce'|'typewriter', dur, ease}} on visual items; " +
            "fx [{type:'shake'|'punch'|'flash', t (item-local), dur, amount, speed?, color?}] and color {brightness, contrast, saturation, warmth, vignette, look?} on video / image items; " +
            "hold:true makes a video item a freeze frame of its in-point; shape {kind:'rect'|'ellipse'|'line'|'arrow', stroke:{on,color,width}, fill:{on,color,opacity}, radius, line:{x1,y1,x2,y2}, head, draw:{on,dur}} on shape items; " +
            "region {mode:'blur'|'pixelate', amount} on region items (it changes what is below its box; keyframe the box to follow something). See docs/EDITOR_PROJECT.md \"Effects\".";

        public static JArray List()
        {
            JObject Tool(string name, string desc, JObject props, params string[] required)
                => new JObject
                {
                    ["name"] = name, ["description"] = desc,
                    ["inputSchema"] = new JObject { ["type"] = "object", ["properties"] = props, ["required"] = new JArray(required) },
                };
            JObject P(string type, string desc) => new JObject { ["type"] = type, ["description"] = desc };
            return new JArray
            {
                Tool("list_clips", "The user's clips (gallery): name, path, duration, mic/chat sidecars.", new JObject()),
                Tool("clip_info", "Facts about one clip: size, fps, codec, duration, sidecars, the user's bookmarks.", new JObject { ["name"] = P("string", "clip file name from list_clips") }, "name"),
                Tool("list_projects", "Saved editor projects (newest first).", new JObject()),
                Tool("open_project", "Open a saved project in the editor.", new JObject { ["id"] = P("string", "project id from list_projects") }, "id"),
                Tool("new_project", "Start a new empty project (it becomes the current one).", new JObject { ["name"] = P("string", "project name"), ["preset"] = P("string", "canvas: 21:9 (default), 16:9, 4:3, 9:16, 1:1") }),
                Tool("get_project", "The current project (canvas, tracks, items, markers, output), its length and undo state.", new JObject()),
                Tool("apply_ops", "Change the project. " + OpsHelp, new JObject
                {
                    ["ops"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "object" }, ["description"] = "operations" },
                    ["label"] = P("string", "undo label shown to the user"),
                }, "ops"),
                Tool("undo", "Undo the last change (the window's and the API's changes share one history).", new JObject()),
                Tool("redo", "Redo.", new JObject()),
                Tool("seek", "Move the editor's playhead.", new JObject { ["t"] = P("number", "seconds") }, "t"),
                Tool("play", "Start playback in the editor window (if open).", new JObject()),
                Tool("pause", "Pause playback in the editor window.", new JObject()),
                Tool("snapshot", "PNG of the composition at time t. source 'render' = the export engine (exact), 'preview' = the open window's live preview (fast).", new JObject
                {
                    ["t"] = P("number", "seconds (default: the playhead)"), ["width"] = P("integer", "PNG width (default 1280)"),
                    ["variant"] = P("string", "main (default) or phone"), ["source"] = P("string", "render (default) or preview"),
                }),
                Tool("render_preview", "Render a short smooth preview video of [t0, t1] (shown in the editor too). Returns its path.", new JObject
                {
                    ["t0"] = P("number", "start seconds"), ["t1"] = P("number", "end seconds"), ["height"] = P("integer", "default 540"),
                }, "t0", "t1"),
                Tool("export", "Queue an export of the current project in the render queue (same options as the Export dialog). One job makes the PC version and, with phone, the 9:16 version next to it as <name>.phone.<ext>. Returns the job (id, planned files).", new JObject
                {
                    ["path"] = P("string", "output file (default: Videos\\Sparta Clips\\Exports\\<project>.<ext>)"),
                    ["container"] = P("string", "mp4 (default), mov, mkv"), ["codec"] = P("string", "h264 (default), hevc or av1"),
                    ["quality"] = P("string", "high (default), normal or small"),
                    ["height"] = P("integer", "output height, 0 = the canvas size"), ["fps"] = P("number", "0 = the canvas rate"),
                    ["phone"] = P("boolean", "also make the 9:16 phone version"), ["phoneHeight"] = P("integer", "phone output height, 0 = 1920"),
                    ["phoneMode"] = P("string", "crop (default) or blur: what the phone version shows for clips without their own phone crop"),
                }),
                Tool("job_status", "Status of a render-queue job (or all jobs): state queued|running|done|failed|cancelled, progress, files.", new JObject { ["id"] = P("string", "job id (omit for all)") }),
                Tool("cancel_job", "Cancel a render-queue job (omit id = the running one). Its files are removed.", new JObject { ["id"] = P("string", "job id") }),
                Tool("remove_job", "Remove a finished job from the render queue list (its files stay).", new JObject { ["id"] = P("string", "job id") }, "id"),
                Tool("detect_bars", "Find black bars (letterbox / pillarbox) in a clip: samples frames across it and returns the picture area as rect {x,y,w,h} (0..1 of the source, use it as set_crop's crop) and px (source pixels). found:false when there are none (partial: the bars when only part of the clip has them); dark scenes are not mistaken for bars.", new JObject
                {
                    ["id"] = P("string", "a video / photo item on the timeline (samples the part it uses)"),
                    ["clip"] = P("string", "or a clip name from list_clips"), ["path"] = P("string", "or a file path"),
                }),
                Tool("generate_captions", "Automatic captions for a clip on the timeline: listens to its sound (speech recognition on this PC) and puts timed captions with word highlighting on the captions track (one undo step; cues of other clips stay). Returns the recognised text. Needs Settings > Automatic captions on (off by default; turning it on downloads the speech model once, about 205 MB); while it is off this returns the error \"Automatic captions are off in Settings\" and downloads nothing.", new JObject
                {
                    ["id"] = P("string", "the video item's id (default: the first clip on the timeline)"),
                    ["source"] = P("string", "auto (default: mic, else chat, else game), mic, chat or game"),
                }),
            };
        }

        private static JObject Ok(JToken data) => new JObject { ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = data.ToString(Formatting.Indented) }) };
        private static JObject Err(string msg) => new JObject { ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = msg }), ["isError"] = true };

        public static async Task<JObject> Call(string name, JObject a)
        {
            try
            {
                switch (name)
                {
                    case "list_clips":
                    {
                        var lib = JObject.Parse(ClipLibrary.ListJson());
                        var arr = new JArray();
                        foreach (var c in (lib["clips"] as JArray ?? new JArray()).OfType<JObject>())
                            arr.Add(new JObject
                            {
                                ["name"] = c["name"], ["path"] = ClipLibrary.PathOf((string?)c["name"] ?? ""), ["duration"] = c["duration"],
                                ["hasMic"] = c["hasMic"], ["hasChat"] = c["hasChat"], ["edited"] = c["edited"],
                                ["modified"] = DateTimeOffset.FromUnixTimeMilliseconds((long?)c["modified"] ?? 0).LocalDateTime.ToString("yyyy-MM-dd HH:mm", Inv),
                            });
                        return Ok(arr);
                    }
                    case "clip_info":
                    {
                        string n = (string?)a["name"] ?? "";
                        string path = ClipLibrary.PathOf(n) ?? throw new ArgumentException("no clip named '" + n + "'");
                        var info = await EditorMedia.ProbeAsync(path);
                        try
                        {
                            var root = JObject.Parse(AppConfig.LoadRaw());
                            if (root["clipBookmarks"]?[n] is JArray bm) info["bookmarks"] = bm.DeepClone();
                        }
                        catch { }
                        return Ok(info);
                    }
                    case "list_projects": return Ok(EditorProjectStore.List());
                    case "open_project":
                        if (!EditorProjectStore.Open((string?)a["id"] ?? "", "api")) return Err("no project with that id");
                        UiShowEditor();
                        return Ok(Summary());
                    case "new_project":
                        EditorProjectStore.NewProject((string?)a["preset"], (string?)a["name"], "api");
                        UiShowEditor();
                        return Ok(Summary());
                    case "get_project":
                    {
                        var s = Summary();
                        s["project"] = EditorProjectStore.Current.DeepClone();
                        return Ok(s);
                    }
                    case "apply_ops":
                    {
                        var ops = a["ops"] as JArray ?? (a["ops"] is JObject one ? new JArray(one) : null);
                        if (ops == null || ops.Count == 0) return Err("'ops' must be a non-empty array");
                        ops = (JArray)ops.DeepClone();
                        await EditorMedia.FillOpsAsync(ops);
                        var r = EditorProjectStore.Apply(ops, "api", (string?)a["label"]);
                        if (!r.Ok) return Err("rejected, nothing changed: " + r.Error);
                        var res = r.ToJson();
                        res["duration"] = EditorProjectStore.Duration(EditorProjectStore.Current);
                        var proj = EditorProjectStore.Current;
                        var changedItems = new JArray();
                        foreach (var it in EditorProjectStore.AllItems(proj)) if (r.Changed.Any(x => (string?)x == (string?)it["id"])) changedItems.Add(it.DeepClone());
                        res["items"] = changedItems;
                        return Ok(res);
                    }
                    case "undo": { var r = EditorProjectStore.Undo("api"); return r.Ok ? Ok(r.ToJson()) : Err(r.Error ?? "nothing to undo"); }
                    case "redo": { var r = EditorProjectStore.Redo("api"); return r.Ok ? Ok(r.ToJson()) : Err(r.Error ?? "nothing to redo"); }
                    case "seek":
                    {
                        double t = Math.Max(0, (double?)a["t"] ?? 0);
                        EditorProjectStore.SetUiState(new JObject { ["playhead"] = t });
                        bool sent = EditorUiLink.Send(new JObject { ["cmd"] = "seek", ["t"] = t });
                        return Ok(new JObject { ["t"] = t, ["window"] = sent });
                    }
                    case "play":
                    case "pause":
                    {
                        bool sent = EditorUiLink.Send(new JObject { ["cmd"] = name });
                        return sent ? Ok(new JObject { ["ok"] = true }) : Err("the editor window is not open");
                    }
                    case "snapshot":
                    {
                        double t = (double?)a["t"] ?? (double?)EditorProjectStore.Current["ui"]?["playhead"] ?? 0;
                        int w = (int?)a["width"] ?? 1280;
                        string variant = (string?)a["variant"] == "phone" ? "phone" : "main";
                        string src = (string?)a["source"] ?? "render";
                        string? b64 = null; string used = src;
                        if (src == "preview")
                        {
                            var reply = await EditorUiLink.RequestAsync(new JObject { ["cmd"] = "snapshot", ["t"] = t, ["width"] = w, ["variant"] = variant }, 15000);
                            if (reply != null) { var jo = JObject.Parse(reply); b64 = (string?)jo["png"]; }
                            if (b64 == null) used = "render";
                        }
                        if (b64 == null)
                        {
                            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                            b64 = Convert.ToBase64String(await EditorJobs.SnapshotAsync(t, w, variant, cts.Token));
                        }
                        return new JObject
                        {
                            ["content"] = new JArray
                            {
                                new JObject { ["type"] = "image", ["data"] = b64, ["mimeType"] = "image/png" },
                                new JObject { ["type"] = "text", ["text"] = $"frame at {t.ToString("0.###", Inv)} s ({variant}, {used})" },
                            },
                        };
                    }
                    case "render_preview":
                    {
                        double t0 = (double?)a["t0"] ?? 0, t1 = (double?)a["t1"] ?? 0;
                        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
                        string path = await EditorJobs.RenderPreviewAsync(t0, t1, (int?)a["height"] ?? 540, null, cts.Token);
                        EditorUiLink.Send(new JObject { ["cmd"] = "previewRendered", ["path"] = path, ["t0"] = t0, ["t1"] = t1 });
                        return Ok(new JObject { ["path"] = path, ["t0"] = t0, ["t1"] = t1 });
                    }
                    case "export":
                    {
                        var opts = (JObject)a.DeepClone();
                        if (opts["phoneMode"] != null)
                        {
                            string mode = (string?)opts["phoneMode"] == "blur" ? "blur" : "crop";
                            EditorProjectStore.Apply(new JArray(new JObject { ["op"] = "set_project", ["set"] = new JObject { ["output"] = new JObject { ["phone"] = new JObject { ["mode"] = mode } } } }), "api", "Phone version");
                        }
                        var job = EditorJobs.Enqueue(opts);
                        return Ok(EditorJobs.JobJson(job));
                    }
                    case "job_status":
                    {
                        string? id = (string?)a["id"];
                        if (string.IsNullOrEmpty(id)) return Ok(EditorJobs.ListJson());
                        var j = EditorJobs.Get(id!);
                        return j == null ? Err("no job '" + id + "'") : Ok(EditorJobs.JobJson(j));
                    }
                    case "cancel_job":
                        return EditorJobs.Cancel((string?)a["id"]) ? Ok(new JObject { ["cancelled"] = true }) : Err("no running or queued job with that id");
                    case "remove_job":
                        return EditorJobs.Remove((string?)a["id"] ?? "") ? Ok(new JObject { ["removed"] = true }) : Err("no finished job with that id");
                    case "detect_bars":
                    {
                        var (path, t0, t1) = BarsSource(a);
                        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                        return Ok(await EditorBars.DetectAsync(path, t0, t1, cts.Token));
                    }
                    case "generate_captions":
                    {
                        if (!EditorCaptionsGen.Enabled) return Err(EditorCaptionsGen.OffError + ". The user can turn it on there (it downloads the speech model once, about 205 MB).");
                        UiShowEditor();
                        var r = await EditorCaptionsGen.GenerateAsync((string?)a["id"], (string?)a["source"], "api", CancellationToken.None);
                        if ((bool?)r["ok"] != true) return Err("no captions: " + (string?)r["error"]);
                        var s = (JObject)r.DeepClone(); s.Remove("style");
                        return Ok(s);
                    }
                    default:
                        return Err("unknown tool '" + name + "'");
                }
            }
            catch (Exception ex) { return Err(ex.Message); }
        }

        /// <summary>The file (and source range) detect_bars looks at: an item id, a clip name or a path.</summary>
        internal static (string path, double t0, double t1) BarsSource(JObject a)
        {
            string? id = (string?)a["id"];
            if (!string.IsNullOrEmpty(id))
            {
                var it = EditorProjectStore.AllItems(EditorProjectStore.Current).FirstOrDefault(i => (string?)i["id"] == id) ?? throw new ArgumentException("no item '" + id + "'");
                string src = (string?)it["src"] ?? throw new ArgumentException("that item has no picture file");
                double inn = (double?)it["in"] ?? 0, dur = (double?)it["dur"] ?? 0, sp = Math.Clamp((double?)it["speed"] ?? 1, 0.05, 8);
                return (src, inn, inn + dur * sp);
            }
            string? clip = (string?)a["clip"];
            if (!string.IsNullOrEmpty(clip)) return (ClipLibrary.PathOf(clip!) ?? throw new ArgumentException("no clip named '" + clip + "'"), 0, 0);
            string? path = (string?)a["path"];
            if (!string.IsNullOrEmpty(path)) return (path!, 0, 0);
            throw new ArgumentException("give id, clip or path");
        }

        private static JObject Summary()
        {
            var p = EditorProjectStore.Current;
            return new JObject
            {
                ["id"] = p["id"], ["name"] = p["name"], ["rev"] = EditorProjectStore.Rev,
                ["duration"] = EditorProjectStore.Duration(p), ["canvas"] = p["canvas"]?.DeepClone(),
                ["canUndo"] = EditorProjectStore.CanUndo, ["canRedo"] = EditorProjectStore.CanRedo,
                ["window"] = EditorUiLink.WindowOpen,
            };
        }

        private static void UiShowEditor() => EditorUiLink.Send(new JObject { ["cmd"] = "show" });
    }
}
