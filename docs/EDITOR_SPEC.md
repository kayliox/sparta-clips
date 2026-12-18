# Sparta Clips editor: what the user asked for (2026-12-18)

A small multi-clip editor inside the app, reached from an "Editor" tab next to Clips / Settings. It must feel
polished and precise ("truly feel like I have the control"). Render engine + project format:
`docs/EDITOR_PROJECT.md` (Services/Editor/EditorRender.cs).

## Must have

1. **Editor tab / button.** New top-level view "Editor". Clips are added from a media bin listing the user's clips
   (thumbnails from the gallery), plus "Add photo", "Add music". Drag from the bin onto the timeline. An "Open in
   editor" action from a clip's page and gallery card puts that clip in a new project.
2. **Timeline.** Multiple video tracks (layers) + audio tracks. Clips can be dragged along time and between tracks,
   trimmed from both ends (handles), split at the playhead (S), deleted (Del), duplicated, and snapped to the playhead,
   other clip edges and the project start (magnetic snapping with a visible snap line; hold Alt to disable).
   Undo/redo (Ctrl+Z / Ctrl+Y) for every change. Multi-select with Shift/Ctrl.
3. **Zoom.** **Ctrl + mouse wheel zooms the timeline around the cursor** (smooth, animated), plain wheel scrolls in
   time, Shift+wheel scrolls tracks. "Fit" button and a zoom slider. Ruler adapts its ticks to the zoom (frames when
   zoomed in far). Same feel as the clip page's timeline zoom (web/app.js, `zoomTlAround`, `setTlView`).
   Navigation: a left-drag on empty track space pans (a flick glides on), Space+drag pans from anywhere, middle-drag
   pans, Shift+drag draws a selection box. Dragging the ruler or the playhead scrubs; holding still about 350 ms zooms
   in around the playhead (a tooltip shows the time and frame), moving the mouse lower gives finer steps, the view
   scrolls at the edges, and on release the zoom eases back with the new position kept.
4. **Canvas / frame presets.** Project frame: **21:9 (default: the user's clips are 21:9, e.g. 3440x1440)**, 16:9,
   4:3, **9:16 phone (social media)**, 1:1. Output sizes per preset (e.g. 21:9 = 2560x1080 or 3440x1440, 16:9 =
   1920x1080, 9:16 = 1080x1920). Changing the preset keeps every item's relative layout.
5. **Picture-in-picture, resize and drag.** In the preview, select an item and drag it, resize from corners/edges
   (Shift = keep aspect), with alignment guides and snapping to the frame centre, thirds and edges ("autogrid").
   Layout presets for selected items: full frame, left half, right half, top/bottom half, 2x2 grid, PiP in each corner.
   Side by side = two clips on two tracks with left/right half boxes.
   Ctrl+drag on a video or photo moves the picture inside its box (the crop pans, the box stays); the wheel over a
   box zooms its picture around the mouse. A clip that fills the phone frame pans with a plain drag. One gesture is one
   undo step.
6. **Crop.** Crop each clip (drag handles on the source frame or numeric), with aspect presets (free, 21:9, 16:9, 4:3,
   9:16, 1:1). Fit mode contain / cover / stretch.
7. **Audio per clip.** Toggle and volume for game audio, mic track and chat track separately (the clip's
   `.mic.wav` / `.chat.wav`). Music tracks with volume and fade in/out. Mute/solo per track. Waveforms on audio items.
8. **Transitions** between clips (fade, fade through black/white, wipes, slides, circle, dissolve, zoom) with
   duration; drag a transition onto a cut or pick it in the inspector.
9. **Text / subtitles.** Text items on any video track: position anywhere (drag, grid snapping), duration on the
   timeline, font size, font, colour, outline/shadow, background box, alignment, fade in/out. Rendered by the UI to a
   transparent PNG per text item and sent to the engine as an image item (engine does not know text).
10. **Photos** as items anywhere (opener / closer / overlay), with duration, fit, fades.
11. **Preview** that plays the composition in real time (canvas compositing of `<video>` / `<img>` elements),
    scrubbing, play/pause (Space), J/K/L, frame step (←/→), and a "Render preview" fallback if real-time playback is
    too heavy. Fullscreen (the transport bar's button or F; Esc or F leaves): only the picture, at its aspect on black,
    covering the whole monitor; a small transport (play, scrub bar with the time, Main / Phone, volume, exit) fades in
    on mouse move and hides with the cursor after 2 s. Playback keys work there, editing keys do not. Fullscreen plays
    the original files instead of the proxies, swapped in on the same frame so playback never stops.
12. **Export.** Same options as the clip page's Export dialog (format MP4 / MOV / MKV, codec H.264 / HEVC, resolution,
    FPS 24 / 30 / 60 / 120 only up to what the sources have, "match source" default) plus:
    **"Also make a phone version"**: one export produces the PC video AND a 9:16 version. For the phone version the
    user chooses what is shown: a crop window per clip (drag a 9:16 frame over the picture, can be animated by keyframe
    later) or "fit with blurred background". Progress + cancel in the existing job pill.
13. **Projects saved automatically** (`%APPDATA%\SpartaClips\projects\*.json`), reopenable from the Editor tab.

14. **Control API for Claude (user request 2026-12-18).** Claude must be able to edit a project WITHOUT driving the
    UI, while the user watches every change happen live in the open editor window.
    - The project model lives in C# (an `EditorProjectStore`), not only in the web page. Every change, from the UI or
      from the API, is an **operation** (add item, move, trim, split, set crop/box, set text, set transition, set audio,
      delete, set canvas, ...) applied by the store, recorded on ONE undo/redo stack, and broadcast to the UI
      (`window.onEditorOps`) so the window updates live. Exports read the store, so they work with the window closed.
    - A local HTTP server inside the app: `127.0.0.1` only, a random token stored in `%APPDATA%\SpartaClips\
      control.json` (with the port), **off by default**, switched on in Settings ("Allow Claude to control the
      editor"). Requests without the token are refused.
    - It speaks **MCP over streamable HTTP** (`/mcp`), so Claude Code connects with an `.mcp.json` entry. Tools:
      list_clips, clip_info, list_projects, open_project, new_project, get_project, apply_ops (batch), undo, redo,
      seek, play/pause, snapshot (PNG of the preview at a time, so Claude can check its work), render_preview,
      export (same options as the Export dialog, incl. the phone version), job_status, cancel_job.
    - When an API change arrives, the UI briefly highlights the changed item and moves the playhead to it.
    - Keep the op format documented in `docs/EDITOR_PROJECT.md` (one schema for UI, API and saved projects).
15. **Extensible model.** Leave room in the item schema for keyframes (position/zoom over time), speed, and caption
    items, even if not built in the first pass. (Superseded by item 16: all of them are now in scope.)
16. **Added 2026-12-18 (user: "do em all").** All ten recommendations are in scope:
    1. **Proxy preview**: small fast proxies per source (cached, keyed by path + mtime) so scrubbing and playback
       in the editor are instant; final render always uses the originals.
    2. **Zoom/pan keyframes** on any visual item (crop and box over time, with easing), e.g. zoom into a kill.
    3. **Phone layout from two crops**: one action turns a 21:9 clip into a 9:16 phone layout (e.g. top = one
       crop, bottom = another crop of the same clip), used by the phone version of the export.
    4. **Slow motion and speed ramps**, made for 120 fps clips (120 -> 30 = clean 4x slow motion), with an
       optional frame blend / motion interpolation for slower than the source allows.
    5. **Auto-captions** from the mic (and optionally chat/game) track, offline (whisper.cpp, model downloaded on
       first use), word timings, editable caption items, styled and burned in.
    6. **Music ducking**: music dips automatically under mic/chat speech (amount, attack, release).
    7. **Bookmarks on the editor timeline**: the clip's saved marks show on its timeline item; project markers too.
    8. **Loudness levelling** to -14 LUFS (two-pass) on export, on by default, with a switch.
    9. **Share to Discord from the editor**, same flow as the clip page share.
    10. **Render queue**: queue several exports (incl. PC + phone versions), run one after another at
        BelowNormal priority, progress per job, cancel, survives closing the editor.
    - Contract for the new fields: `docs/EDITOR_PROJECT.md` (format v2). Owner of the engine-side work (render
      engine, captions, proxies, queue service): the engine lane; the UI lane builds the editor UI, store, API
      and wiring on top.
17. **Feel.** The UI must be as snappy and polished as possible: no visible lag on drag/trim/zoom (60+ fps
    interaction, work off the main thread, rAF-batched updates), smooth Ctrl+wheel zoom anchored at the mouse,
    magnetic snapping with visible guides, hover states, tooltips with shortcuts, keyboard-first editing. Follow
    the open-source FilmCraft editor (MIT/Apache, `storytold/filmcraft`) as closely as possible for ideas:
    timeline behaviour, tools, inspector layout, markers, ducking and loudness UI, captions track.

## Resources (user's PC: Radeon RX 7900 XTX, Ryzen X3D)

- Decode on the GPU (D3D11VA) and encode on the GPU (AMF) when GPU-safe mode is off; the CPU does the filter graph
  (scale/overlay/xfade) in parallel with ffmpeg threads.
- Fallback to x264/x265 on the CPU when GPU-safe mode is on or the GPU encoder refuses.
- Never run heavy renders at normal priority while a game is in the foreground (BelowNormal).

## Also asked in the same request (outside the editor) — done in the clip page

- Restore button after "Delete mic/chat track" (tracks are set aside in `.removed`).
- Mic / chat switches in Export and Share.
- Export options: container, codec, resolution, FPS with "Source" default.
