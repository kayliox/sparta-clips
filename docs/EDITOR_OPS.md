# Sparta Clips editor: operations reference

A project changes in only one way: a batch of operations sent to
`EditorProjectStore.Apply` (Services/EditorApi). The editor window, the
control API (docs/CONTROL_API.md) and the tests all send the same operations.
The render contract the engine reads is in docs/EDITOR_PROJECT.md.

- A batch is **one undo step** and is **all or nothing**: if one op throws,
  the whole batch is rejected and the project does not change.
- The window and the API share **one** undo/redo history (300 steps).
- Batches sent with the same merge key within 2 s become one undo step
  (slider drags, typing).
- Every applied batch is autosaved (800 ms later) and pushed to an open
  window as `window.onEditorOps({rev, source, label, changed, project,
  canUndo, canRedo})`.
- Times are seconds. Rectangles `{x, y, w, h}` are fractions 0..1
  (`crop` = part of the source frame, `box` = place on the canvas).

Apply result:

```jsonc
{ "ok": true, "error": null, "rev": 42, "changed": ["i1"], "created": ["i7"], "canUndo": true, "canRedo": false }
```

## Project fields (v2)

```jsonc
{
  "version": 2, "id": "20261218-091100-…", "name": "Project 18 Dec 09:11", "created": 1766045460000,
  "canvas": { "w": 3440, "h": 1440, "fps": 60, "bg": "#000000", "preset": "21:9" },   // presets 21:9 16:9 4:3 9:16 1:1, or "custom"
  "tracks": [                       // array order = z-order of video tracks (first = bottom)
    { "id": "v1", "kind": "video", "name": "Video 1", "muted": false, "hidden": false, "solo": false, "locked": false },
    { "id": "a1", "kind": "audio", "name": "Music" },
    { "id": "c1", "kind": "captions", "name": "Captions", "style": { /* caption style */ }, "items": [ /* cues */ ] }
  ],
  "items": [ /* video, image, text and audio items */ ],
  "markers": [ { "id": "k1", "t": 12.5, "label": "kill", "color": "#ffb030" } ],
  "output": {
    "loudness": { "on": true, "lufs": -14 },
    "phone": { "mode": "crop" },                                  // "crop" | "blur": clips without their own phone crop
    "variants": [ { "name": "phone", "canvas": { "w": 1080, "h": 1920 } } ]
  },
  "ui": { "playhead": 0, "pps": 80, "x0": 0, "variant": "main" }  // view state only (EditorSetUi), not in the undo history
}
```

### Item fields

| Field | Items | Meaning |
|---|---|---|
| `id`, `track`, `type` | all | `type`: video, image, text, shape, region, audio |
| `src` | video, image, audio | absolute path; `clip` (a library clip name) is turned into `src` before the op runs. Text, shape and region items have none |
| `start`, `dur` | all | timeline position and length |
| `in` | video, audio | where in the source the item starts |
| `srcDur`, `srcW`, `srcH`, `srcFps`, `hasAudio` | video, image, audio | filled in from ffprobe when the item is added |
| `crop`, `box`, `fit` | visual | `fit`: contain, cover, fill |
| `opacity`, `fadeIn`, `fadeOut` | all | fades in seconds |
| `blur` | visual | background blur (the phone "blur" mode uses it) |
| `speed` | video | 0.1 to 4 (slow motion below 1) |
| `ramp` | video | speed ramp `[{t, v, ease}]`, item-local times; overrides `speed` |
| `interp` | video | slow-motion frames: `"none"` (repeat frames, default), `"blend"` (blend neighbours) or `"mci"` (motion interpolation) |
| `kf` | visual | keyframes `{box: [{t,x,y,w,h,ease}], crop: [...], opacity: [{t,v,ease}]}` |
| `variants` | visual | per-output overrides: `{phone: {box, crop, hidden}, main: {hidden}}` |
| `phonePair` | video | the id of the clip this muted copy belongs to (phone layout) |
| `trans` | visual | transition INTO this item `{type, dur}`; the item overlaps the previous one by `dur` |
| `audio` | video | `{game|mic|chat: {on, vol, path}}`; mic/chat paths are the clip's sidecars |
| `vol`, `duck` | audio | `duck: {on, by: ["mic","chat","game"], db, attack, release}` |
| `text` | text | `{value, font, size, bold, italic, color, align, valign, lineHeight, outline: {on,color,width}, shadow: {on,color,blur,x,y,opacity}, bg: {on,color,opacity,pad,radius}}`; `size` = fraction of the canvas short side. Lower third: `sub`, `subSize`, `subColor`, `accent`. Counter: `counter: {on, mode: "markers"|"keys", from, step, decimals, keys: [{t, v, ease}]}` with `{n}` in `value` |
| `anim` | visual except region | `{in: {type, dur, ease}, out: {...}}`; types fade, pop, scale, slideleft, slideright, slideup, slidedown, bounce, typewriter (text only); ease linear, in, out, inout; dur 0.05 to 10 |
| `fx` | video, image | camera effects `[{type: "shake"|"punch"|"flash", t, dur, amount, speed?, color?}]`, item-local `t` |
| `color` | video, image | `{look, brightness, contrast, saturation, warmth, vignette}`; look vivid, cinematic, warm, cold, bw or custom |
| `hold` | video | `true` = freeze frame: the frame at `in` for the whole length, no sound |
| `shape` | shape | `{kind: "rect"|"ellipse"|"line"|"arrow", stroke: {on,color,width}, fill: {on,color,opacity}, radius, line: {x1,y1,x2,y2}, head, draw: {on,dur}}` |
| `region` | region | `{mode: "blur"|"pixelate", amount}`, amount 1 to 200 (pixels of a 1080p picture); blurs or pixelates what is below it inside its `box` |

Eases: `linear`, `in`, `out`, `inout`, `hold`.

The effects fields are described in full in docs/EDITOR_PROJECT.md, "Effects".
Bad values (an unknown type, look, shape or mode, a typewriter on a clip, a
camera effect or colour on text, a transition on a region) reject the batch.

Caption cue (inside a captions track): `{id, start, dur, text, words?: [{t, d, w}]}`
(word times are cue-local). Caption track style: `{font, size, color, bold,
outline: {on,color,width}, bg: {on,color,opacity}, pos: {x,y}, align, highlight}`.

## Operations

Each op is an object with `"op"` plus its fields.

### Tracks

| Op | Fields | Notes |
|---|---|---|
| `add_track` | `track: {kind, name?, id?}`, `index?` | kind video, audio or captions. Video goes above the top video track, the others at the end |
| `update_track` | `id`, `set: {name, muted, hidden, solo, locked, style}` | |
| `delete_track` | `id` | deletes its items too |
| `move_track` | `id`, `index` | |

### Items

| Op | Fields | Notes |
|---|---|---|
| `add_item` | `item: {type, clip or src, track?, start, dur?, in?, …}` | missing fields get defaults; video gets its mic/chat sidecars; `dur` is cut to the source length. Text, shape and region need no source (default length 4 s); a shape gets the default look of its kind, a region `{mode: "blur", amount: 18}` |
| `update_item` | `id`, `set: {…}` | deep merge; `null` removes a field. `crop`, `box`, `ramp`, `words`, `pos` are replaced whole |
| `move_item` | `id`, `start?`, `track?` | |
| `trim_item` | `id`, `edge: "start"|"end"`, `t` | timeline time of the new edge; keeps the source in sync (also with speed ramps) and shifts keyframes |
| `split_item` | `id`, `t` | the right half gets a new id; caption words go to their half. Camera effects go to the half they play in; the left half keeps the in animation, the right half the out animation; a marker counter's right half starts where the left half ended |
| `delete_items` | `ids` | items or caption cues |
| `duplicate_items` | `ids`, `offset?`, `track?` | default offset = right after the group |
| `set_transition` | `id`, `type`, `dur` | 18 types: fade, fadeblack, fadewhite, wipeleft, wiperight, wipeup, wipedown, slideleft, slideright, slideup, slidedown, circleopen, circleclose, dissolve, zoomin, flash, glitch, whippan. `none` removes it and puts the item back on the cut. Not on regions |
| `layout` | `ids`, `preset`, `variant?` | full, left, right, top, bottom, side, stack, grid, pip-tl, pip-tr, pip-bl, pip-br, center. With `variant: "phone"` only the phone box and fit change (halves cover their part, PiP and full contain), the main version stays |

### Canvas and project

| Op | Fields | Notes |
|---|---|---|
| `set_canvas` | `preset?`, `w?`, `h?`, `fps?`, `bg?` | 21:9 at 1440 = 3440x1440; sizes are made even |
| `set_project` | `set: {name, output: {…}}` | `id`, `version`, `items`, `tracks`, `canvas` can't be set here |

### Markers

| Op | Fields |
|---|---|
| `add_marker` | `t`, `label?`, `color?`, `markerId?` |
| `update_marker` | `id`, `set: {t, label, color}` |
| `delete_marker` | `id` |

### Keyframes

| Op | Fields | Notes |
|---|---|---|
| `set_keyframe` | `id`, `prop: "box"|"crop"|"opacity"`, `t`, `value?`, `ease?` | `t` is item-local. Without `value` the current value is keyed. A key at the same time is replaced |
| `delete_keyframe` | `id`, `prop`, `t?` | without `t` all keys of that property go |

### Effects

| Op | Fields | Notes |
|---|---|---|
| `freeze_frame` | `id`, `t`, `hold?`, `ripple?` | stops a video clip on the frame at timeline time `t` for `hold` seconds (0.1 to 60, default 2), then it plays on from the same frame. The clip is split at `t` and a frozen copy (`hold: true`, no sound) goes between the halves. `ripple: "track"` (default) moves the later items of the track by `hold`; `"all"` moves every later item, marker and caption cue. Label "Freeze frame" |
| `add_lower_third` | `title?`, `sub?`, `accent?`, `color?`, `text?`, `start?`, `dur?`, `track?`, `box?` | a text item in the lower-third style: bottom left, dark rounded box, accent bar, second line, slides in and fades out. `text` overrides any style field. Label "Add lower third" |
| `set_look` | `id` or `ids`, `look` | writes the look's colour values into `color` (vivid, cinematic, warm, cold, bw); `none` removes the colour. Video and image only |
| `set_crop` | `id`, `ids` or `src`, `crop` {x,y,w,h}, `fit?`, `phone?` | sets the part of the source that clips and photos show (0..1 of the source). `src` = every clip and photo of that file. Replaces crop keyframes; a full crop removes the crop. `fit` `cover` (fill the box) or `contain`. `phone: true` sets the phone version's crop and fit too; otherwise the phone version keeps its own. The control API's `detect_bars` gives the crop that removes black bars |

Everything else is plain fields set with `add_item` / `update_item`: `anim`,
`fx`, `color`, `shape`, `region`, the text's lower-third and counter fields.
Examples:

```jsonc
[
  { "op": "add_item", "item": { "type": "shape", "track": "v2", "start": 3, "dur": 3, "shape": { "kind": "arrow", "draw": { "on": true } } } },
  { "op": "add_item", "item": { "type": "region", "track": "v3", "start": 0, "dur": 8, "box": { "x": 0.02, "y": 0.8, "w": 0.3, "h": 0.15 }, "region": { "mode": "pixelate", "amount": 30 } } },
  { "op": "update_item", "id": "i1", "set": { "fx": [ { "type": "punch", "t": 2.4, "dur": 0.6, "amount": 0.2 } ], "anim": { "in": { "type": "pop", "dur": 0.4 } } } },
  { "op": "set_look", "id": "i1", "look": "cinematic" },
  { "op": "freeze_frame", "id": "i1", "t": 4.0, "hold": 1.5 },
  { "op": "add_lower_third", "title": "Kymo", "sub": "Triple kill", "start": 1, "dur": 4 },
  { "op": "add_item", "item": { "type": "text", "track": "v4", "start": 0, "dur": 20, "text": { "value": "Kills: {n}", "counter": { "on": true, "mode": "markers" } } } }
]
```

### Phone version

| Op | Fields | Notes |
|---|---|---|
| `phone_layout` | `id`, `split?`, `top?: {x,y,w}`, `bottom?: {x,y,w}` | one clip becomes a 9:16 layout of two crops: the clip shows the top crop, a muted copy on a new "Phone bottom" track shows the bottom crop and is hidden in the main version (`variants.main.hidden`). Adds the phone output if missing. Running it again updates the same copy |

### Captions

| Op | Fields | Notes |
|---|---|---|
| `add_caption` | `start`, `dur`, `text`, `words?`, `track?` | makes a captions track when there is none |
| `set_captions` | `items: [{start, dur, text, words?}]`, `style?`, `track?` | replaces every cue of the track (generated captions land as one undo step) |

Automatic captions (the inspector's "Generate captions" button, the bridge's
`EditorGenerateCaptions(itemId, source)` and the control API's
`generate_captions`) listen to one clip's sound (mic, else chat, else game, or
the source picked) and send one `set_captions` to the first captions track:
cues that overlap the clip's time on the timeline are replaced, the others
stay. Undo removes them in one step.

They need the setting Settings > Automatic captions (`settings.autoCaptions`,
off by default; on at the first start of a copy that already has the speech
model). While it is off the button opens a short prompt instead, the bridge and
`generate_captions` return "Automatic captions are off in Settings", and
nothing is downloaded. Turning it on downloads the speech model once (about
205 MB) into `%APPDATA%\SpartaClips\tools\whisper\`; "Remove speech model"
deletes that folder and turns the setting off.
