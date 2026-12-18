# Sparta Clips editor: project format and render contract (v2)

The editor screen (web/editor.js) produces a project as JSON. The render engine
(Services/Editor/EditorRender.cs, with EditorRender.Motion.cs, EditorRender.Audio.cs
and EditorCaptions.cs) turns that JSON into one ffmpeg command. This file is the
contract between the two. Times are seconds (double). Paths are absolute Windows
paths.

How a project is CHANGED (operations, undo, the control API) is in
[EDITOR_OPS.md](EDITOR_OPS.md). The UI project is turned into the engine's
project by `Services/EditorApi/EditorEngineProject.cs`; everything below is what
the engine reads.

Format v1 projects (`"version": 1` or no version) render exactly as before. v2
only adds fields; an item without the new fields renders as in v1. The one
default that differs by version: loudness levelling is ON for v2 when
`output.loudness` is missing, OFF for v1.

## Project

```jsonc
{
  "version": 2,
  "canvas": { "w": 1920, "h": 1080, "fps": 60, "bg": "#000000" },   // w, h made even
  "duration": 0,          // optional; 0 or missing = end of the last item (or caption)
  "tracks": [             // ARRAY ORDER is the z-order of video tracks: first = bottom
    { "id": "v1", "kind": "video", "muted": false, "hidden": false },
    { "id": "a1", "kind": "audio", "muted": false },
    { "id": "c1", "kind": "captions", "hidden": false, "style": { /* see Captions */ }, "items": [ /* cues */ ] }
  ],
  "items": [ /* see below */ ],
  "markers": [ { "id": "k1", "t": 12.5, "label": "kill", "color": "#ffb030" } ],   // ignored by the render
  "output": {
    "loudness": { "on": true, "lufs": -14 },
    "variants": [ { "name": "phone", "canvas": { "w": 1080, "h": 1920 } } ]
  }
}
```

A `hidden` video track draws nothing. A `muted` track contributes no sound
(video tracks: the sound of their clips; audio tracks: everything on them).
`solo`, `locked`, `name`, `markers` and `ui` are editor state; the engine
ignores them (EditorEngineProject applies `solo` before the engine sees it).

## Visual items (on video tracks)

```jsonc
{
  "id": "i1", "track": "v1",
  "type": "video",                 // or "image"
  "src": "C:\\...\\clip.mp4",      // image: png / jpg / webp / bmp
  "start": 0.0,                    // position on the timeline
  "dur": 10.5,                     // length on the timeline (after speed)
  "in": 2.0,                       // video only: where in the source it starts
  "crop": { "x": 0, "y": 0, "w": 1, "h": 1 },   // part of the SOURCE frame, as fractions
  "box":  { "x": 0, "y": 0, "w": 1, "h": 1 },   // where it goes on the CANVAS, as fractions
  "fit": "contain",                // "contain" | "cover" | "fill"
  "opacity": 1,
  "blur": 0,                       // v2: gaussian blur strength, see Blur
  "hidden": false,                 // v2: draws nothing and makes no sound
  "fadeIn": 0, "fadeOut": 0,       // seconds; picture alpha (and the clip's sound)
  "trans": { "type": "fade", "dur": 0.5 },      // optional, see Transitions
  "speed": 1,                      // v2, video only: 0.1 .. 4
  "ramp": [ { "t": 0, "v": 1, "ease": "inout" }, { "t": 2, "v": 0.3 } ],  // v2, video only; overrides speed
  "interp": "none",                // v2, video only: "none" | "blend" | "mci"
  "kf": {                          // v2: keyframes, item-local times
    "box":  [ { "t": 0, "x": 0, "y": 0, "w": 1, "h": 1, "ease": "out" } ],
    "crop": [ { "t": 0, "x": 0, "y": 0, "w": 1, "h": 1 } ],
    "opacity": [ { "t": 0, "v": 0 }, { "t": 1, "v": 1 } ]
  },
  "variants": {                    // v2: per-output overrides, see Variants
    "phone": { "box": { "x": 0, "y": 0, "w": 1, "h": 0.5 }, "crop": { "x": 0.2, "y": 0, "w": 0.6, "h": 1 } },
    "main":  { "hidden": true }
  },
  "audio": {                       // video only
    "game": { "on": true, "vol": 1 },                               // the mp4's own audio stream
    "mic":  { "on": true, "vol": 1, "path": "C:\\...\\clip.mic.wav" },
    "chat": { "on": false, "vol": 1, "path": "C:\\...\\clip.chat.wav" }
  }
}
```

Rules:

- `crop` selects a rectangle of the source. The cropped picture is then placed in
  `box`: `contain` scales it to fit inside the box keeping its shape (the rest of
  the box stays TRANSPARENT, not black), `cover` fills the box and cuts the
  overflow, `fill` stretches.
- `box` may reach outside the canvas (negative x, or x + w > 1). The part outside
  is cut off.
- Items on higher tracks are drawn over lower tracks. Within one track, a later
  item is drawn over an earlier one where they overlap in time.
- Where no item covers the canvas, the canvas colour `bg` shows.
- `mic` / `chat` WAV files run on the same clock as the video source: second 0 of
  the WAV is second 0 of the video file. A missing file or `on: false` = silent.
- A source without an audio stream must not break the render (`game` is then
  simply silent).
- Text items are NOT drawn by the engine. The editor draws each text item to a
  transparent full-canvas PNG and sends it as an `image` item with `box` =
  `{0,0,1,1}` and `fit` = `fill` (EditorEngineProject does this). Text sizes in
  the editor are fractions of the canvas SHORT side, so a text drawn for the
  main canvas and for a phone variant has the same relative size.
- Captions are the exception: a `captions` track is burned in by the engine (see
  Captions).

### Speed, ramps and slow motion

- `speed` plays the source faster (> 1) or slower (< 1), clamped to 0.1 .. 4.
  `dur` is the length on the TIMELINE: the item uses `dur * speed` seconds of the
  source after `in`.
- `ramp` is a speed curve over the item's timeline: keys `{t, v, ease}`, `t`
  item-local (0 = the item's start), `v` the speed (0.1 .. 4). Before the first
  key the first speed holds, after the last key the last. The source position is
  the integral of the curve, so a ramp never jumps in the source.
- Speed 1 without a ramp is the v1 path (same frames, same sound).
- Picture: each output frame shows the newest source frame at or before its
  source time. Where the source has fewer frames than the canvas needs (slow
  motion), `interp` decides: `none` repeats frames, `blend` cross-blends
  neighbours (ffmpeg `framerate`), `mci` uses motion interpolation
  (`minterpolate`, slow to render). Sources with enough frames ignore `interp`.
- Sound keeps its pitch (atempo). A constant speed below 0.25 is silent. A ramp
  is cut into pieces wherever its speed moved 3 % (at least 3 frames long); each
  piece is time-stretched to exactly its timeline length and the pieces are
  joined with 15 ms crossfades, so picture and sound stay in sync (measured
  within ~11 ms). Ramp pieces slower than 0.25 are silent.

### Keyframes and easing

`kf.box`, `kf.crop` (fields `x, y, w, h`) and `kf.opacity` (field `v`) animate
the item. Times are item-local timeline seconds. When a property has keyframes
they replace its static value; before the first key the first value holds,
after the last key the last. Missing fields take the defaults (rect = 0,0,1,1;
opacity = 1).

An item with a negative `start` (a range render that begins inside it) is cut
at 0: its keyframes, speed ramp and fade-in move with the cut, so the picture
at each moment is the same as in the full render.

The `ease` of a key shapes the segment that LEAVES it (u = 0..1 between the two
keys, value = a + (b - a) * e(u)):

| ease | e(u) |
|---|---|
| `linear` (default) | u |
| `in` | u³ |
| `out` | 1 - (1 - u)³ |
| `inout` | u < 0.5: 4u³; else 1 - (-2u + 2)³ / 2 |
| `hold` | 0 (the value jumps at the next key) |

`easein`, `easeout`, `easeinout` are accepted as aliases. The same curves apply
to `ramp` keys.

### Blur

`blur` blurs the item's finished picture (after crop, fit, opacity and
keyframes): a gaussian blur with sigma = `blur * canvas height / 1080`, capped at
300. 0 = off, values above 500 are clamped. The phone "blur" mode uses it for the
blurred, darkened copy behind the clip (blur 40, opacity 0.55, fit cover).

### Variants

`output.variants` lists extra outputs, each with a name and its own `canvas`
(fields override the main canvas; missing ones are kept). Rendering a variant
(`RenderAsync(..., variant: "phone")`) applies each item's
`variants.<name>` first:

- `hidden`, `fit`, `opacity`, `blur` replace the item's value;
- `box`, `crop` replace the value AND drop the item's keyframes for that
  property; an `opacity` override drops the opacity keyframes;
- `kf` replaces the named keyframe lists (`kf.box` etc.).

`main` is the name of the normal output: `variants.main` overrides apply to the
plain render (variant `null` or `"main"`). This is how the phone layout's muted
second copy is hidden in the main version (`variants.main.hidden = true`).

Two-crop phone layout (the `phone_layout` op): the clip shows the top crop in
`variants.phone.box = {0, 0, 1, split}`, a muted copy on its own track shows the
bottom crop in `{0, split, 1, 1 - split}` and carries `variants.main.hidden`.
Use `fit: cover` (or a crop with the box's shape) so each half fills its box.

The editor sends the engine one project that carries every output
(EditorEngineProject builds it); the engine applies the variant overrides
itself. One render-queue job renders the main output and then each variant
from that same project, the phone file next to the main one as
`<name>.phone.<ext>`.

## Transitions

`trans` describes how an item ENTERS. Two items on the same track overlap on the
timeline for `trans.dur` seconds (`b.start == a.start + a.dur - trans.dur`), and
during that overlap the picture goes from A to B with the named effect. The sound
of A fades out and the sound of B fades in over the same time.

If nothing overlaps the item on its own track, the transition plays against
whatever is below it (lower tracks, or the canvas colour).

Types (same names and looks as ffmpeg's `xfade`):
`fade`, `fadeblack`, `fadewhite`, `wipeleft`, `wiperight`, `wipeup`, `wipedown`,
`slideleft`, `slideright`, `slideup`, `slidedown`, `circleopen`, `circleclose`,
`dissolve`, `zoomin`.

## Audio items (on audio tracks)

```jsonc
{ "id": "m1", "track": "a1", "type": "audio", "src": "C:\\...\\music.mp3",
  "start": 0, "dur": 30, "in": 0, "vol": 0.6, "fadeIn": 1, "fadeOut": 2,
  "duck": { "on": true, "by": ["mic", "chat"], "db": -12, "attack": 150, "release": 500, "threshold": -40 } }
```

`duck` (v2) lowers this item while someone talks:

| Field | Default | Meaning |
|---|---|---|
| `on` | true | |
| `by` | `["mic","chat"]` | which sounds of the video items count as talking: `mic`, `chat`, `game`. Only sounds that are on, not muted and audible in the render count |
| `db` | -12 | how far the item goes down (0 .. -60; a positive number is read as negative) |
| `attack` | 150 | ms to go down |
| `release` | 500 | ms to come back up |
| `threshold` | -40 | dBFS level of the talking sound that counts as talking |

Talking is found by an analysis pass (10 ms steps); short gaps under 0.25 s are
bridged and blips under 0.1 s ignored, so the music does not pump between words.

## Captions (captions tracks, v2)

A track with `kind: "captions"` is burned into the picture, above every video
track, with libass. A hidden captions track is not drawn. Cues:

```jsonc
{ "id": "q1", "start": 4.1, "dur": 2.8, "text": "Welcome back everyone",
  "words": [ { "t": 0.0, "d": 0.4, "w": "Welcome" }, { "t": 0.4, "d": 0.3, "w": "back" } ] }
```

`start` is timeline time; `words` times are CUE-LOCAL (0 = the cue's start) and
follow the space-separated words of `text` in order (across lines). `\n` in the
text breaks a line.

Style (the track's `style`, the shape the editor writes; defaults shown):

```jsonc
{ "font": "Segoe UI", "size": 0.055, "color": "#ffffff", "bold": true, "italic": false,
  "outline": { "on": true, "color": "#000000", "width": 0.12 },
  "bg": { "on": false, "color": "#000000", "opacity": 0.55 },
  "pos": { "x": 0.5, "y": 0.86 }, "align": "center", "highlight": "#ffd23f" }
```

- `size` is a fraction of the canvas SHORT side (min(w, h)); a value above 1 is
  read as pixels on a 1080 px short side. So 0.055 is ~59 px on 1080p and on a
  1080x1920 phone canvas alike.
- `outline.width` is a fraction of the font size.
- `bg` draws a box behind each line, padded by 0.3 x the font size, at
  `bg.opacity`.
- The text block sits in a box 90 % of the canvas wide and is centred
  vertically on `pos.y`. `align: center` centres it on `pos.x`; `left` / `right`
  put it against that box's left / right edge (plus the padding).
- `highlight`: while a word is spoken (cues with `words`), that word is drawn in
  this colour. `null` or `""` turns it off.

## Output

The container follows the output file's extension: `.mp4` (default) and `.mov`
get `+faststart`, `.mkv` is Matroska. The video codec is whatever the caller's
encoder arguments say (H.264 / HEVC / AV1, GPU or CPU); the canvas size and fps
are kept (constant frame rate), with a keyframe at least every 2 seconds. Sound
is AAC stereo 48 kHz at 192 kb/s. A render writes to a temporary file next to
the target and is moved into place only after ffprobe reads a real duration from
it (any container), so a failed or cancelled render leaves nothing behind.

All sound is mixed without normalisation. Loudness (`output.loudness`, v2):
when on, the whole mix is measured with ffmpeg's EBU R128 meter (`ebur128`,
integrated loudness) and one gain is applied so the result lands on `lufs`
(-14 by default, -40 .. -5; refined in up to 4 measuring passes, gain limited to
±40 dB). Then a limiter at 0.95 stops loud mixes from clipping. A silent mix is
left alone. When the project has no sound at all, the file still has a silent
audio track.

Video sources are decoded on the graphics card (`-hwaccel d3d11va`) unless the
app is in GPU-safe mode; if such a render fails, it is retried once with CPU
decoding. The picture is the same either way.
