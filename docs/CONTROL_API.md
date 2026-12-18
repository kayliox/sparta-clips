# Sparta Clips editor: control API (MCP)

Sparta Clips can let Claude Code (or any MCP client) edit and export editor
projects while you watch. Every change goes through the same operations and
the same undo history as the editor window (docs/EDITOR_OPS.md), so you see
each edit live and can undo it with Ctrl+Z.

## Turning it on

Settings, **Allow Claude to control the editor**. It is **off by default**.

When it is on, the app starts a small MCP server (streamable HTTP, JSON
responses) on `127.0.0.1` and writes `%APPDATA%\SpartaClips\control.json`:

```jsonc
{
  "enabled": true,
  "port": 51234,                       // kept between sessions while it is free
  "url": "http://127.0.0.1:51234/mcp",
  "token": "<64 hex characters>",
  "mcpJson": {                         // paste this into a project's .mcp.json
    "mcpServers": {
      "sparta-clips": {
        "type": "http",
        "url": "http://127.0.0.1:51234/mcp",
        "headers": { "Authorization": "Bearer <token>" }
      }
    }
  }
}
```

**Show setup file** next to the switch shows it in Explorer. Copy the `mcpJson` part into
`.mcp.json` (or add it with `claude mcp add`), then restart Claude Code.
Turning the switch off stops the server at once.

## Tools

| Tool | What it does |
|---|---|
| `list_clips` | the clips in the gallery: name, path, duration, mic/chat sidecars |
| `clip_info` `{name}` | size, fps, codec, duration, sidecars, bookmarks of one clip |
| `list_projects` | saved projects, newest first |
| `open_project` `{id}` | open a saved project |
| `new_project` `{name?, preset?}` | start a new empty project (canvas 21:9 by default) |
| `get_project` | the current project, its length and undo state |
| `apply_ops` `{ops, label?}` | change the project: one batch = one undo step, all or nothing |
| `undo`, `redo` | shared with the window |
| `seek` `{t}`, `play`, `pause` | the window's playhead and playback |
| `snapshot` `{t?, width?, variant?, source?}` | PNG of the picture at `t`. `source: "render"` (default) uses the export engine, `"preview"` the open window |
| `render_preview` `{t0, t1, height?}` | a short preview video of a range; also shown in the window |
| `export` `{path?, container?, codec?, quality?, height?, fps?, phone?, phoneHeight?, phoneMode?}` | queue an export in the render queue, like the Export dialog. One job makes the PC version and, with `phone`, the 9:16 version next to it as `<name>.phone.<ext>`. Container mp4, mov or mkv (written directly). Returns the job id and its planned files |
| `job_status` `{id?}` | one job or all of them: state (queued, running, done, failed, cancelled), progress, files |
| `cancel_job` `{id?}` | cancel a job (default: the running one); its unfinished files are removed |
| `remove_job` `{id}` | remove a finished job from the queue list; its files stay |
| `generate_captions` `{id?, source?}` | automatic captions for a clip on the timeline (default: the first clip). `source`: auto (mic, else chat, else game), mic, chat or game. Needs Settings > Automatic captions to be on (it is off by default); while it is off the call fails with "Automatic captions are off in Settings" and nothing is downloaded. Speech recognition runs on this PC; the model (about 205 MB) is downloaded once when the user turns the setting on. The cues land on the captions track as one undo step; returns the recognised text |

The render queue survives a restart: a job that was running when the app
closed goes back to the queue and starts again.

A library clip goes on the timeline with
`{"op": "add_item", "item": {"clip": "<name from list_clips>", "track": "v1", "start": 0}}`.
The app fills in the path, length, size and sidecars.

## Security

- **Off by default.** Nothing listens until the user turns the switch on.
- **Loopback only.** The server binds to `127.0.0.1`; other machines can't
  reach it.
- **Token.** Every request needs `Authorization: Bearer <token>` (or
  `X-Sparta-Token`). The token is 32 random bytes, kept only in
  `control.json` in the user's AppData; it is compared in constant time.
  Requests without it get 401.
- **No browser access.** Requests with an `Origin` other than
  127.0.0.1/localhost, or a `Host` header other than 127.0.0.1/localhost, get
  403. That blocks web pages (CSRF and DNS rebinding).
- **Same rules as the window.** The API can only do what the editor can do:
  edit the project, preview and export. Exports write new files; the user's
  clips are only read.
