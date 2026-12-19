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
  "src": "C:\\...\\clip.mp4",      // image: png / jpg / webp / gif / bmp (animated GIF / WebP play, see seq)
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
- Text and shape items are NOT drawn by the engine. The editor draws each one
  to a transparent PNG the size of its box (in output pixels) and sends it as an
  `image` item with its own `box` and `fit` = `fill` (EditorEngineProject does
  this). A text or shape that changes over time (a counter, a typewriter, a
  shape that draws on) becomes a picture sequence, see Effects. Text sizes in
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

Three more are built by the engine itself (EditorRender.Effects.cs; the preview
in web/editor-preview.js draws the same):

| Type | Look (p = 0..1 over the transition) |
|---|---|
| `flash` | A until p = 0.5, then B; a white layer on top with alpha 1 - abs(1 - 2p) (full white in the middle) |
| `glitch` | the picture cut into 14 horizontal slices (rows rounded to even pixels); g = 1 - abs(1 - 2p); per time step (12 over the transition) each slice jumps sideways by round(0.09 * width * g * rnd(i, s)) with wrap-around, and shows B once p > 0.5 + 0.35 * g * rnd(i + 31, s). `rnd(a, b)` = 2 * fract(sin(12.9898a + 78.233b) * 43758.5453) - 1 |
| `whippan` | A and B side by side, the view sliding from A to B with the `inout` curve; a horizontal blur (sigma 2 % of the width) that peaks halfway (sin(pi * p)) |

A transition runs inside the union of the two pictures' areas (for a moving
picture: the union over its whole life), not the whole canvas, so letterboxed
clips keep their bars. Progress counts whole frames: frame k of an n-frame
transition shows p = k / n. A range render that starts inside a transition
keeps its real progress (the cut-off frames are added in front and dropped).

## Effects

The effects pack: item animations, camera effects and colour on clips, freeze
frames, lower thirds, counters, shapes and blur / pixelate regions. The maths is
in Services/Editor/EditorEffects.cs and, line for line, in web/editor-core.js
(`E.fx`), so the preview and the export agree. Everything is plain project data,
changed by ops (docs/EDITOR_OPS.md) and undone like any other edit.

### Animation in and out (`anim`)

```jsonc
"anim": {
  "in":  { "type": "pop",  "dur": 0.4, "ease": "out" },
  "out": { "type": "fade", "dur": 0.3, "ease": "out" }
}
```

On any visual item except regions. Types: `fade`, `pop`, `scale`, `slideleft`,
`slideright`, `slideup`, `slidedown`, `bounce`, and `typewriter` (text only).
`dur` 0.05 .. 10 s (default 0.5); `ease` one of `linear`, `in`, `out`
(default), `inout`. If in + out are longer than the item, both shrink in
proportion. The out animation is the in animation played backwards, over the
item's last `dur` seconds.

With u = 0..1 through the animation and e = ease(u):

| Type | Effect |
|---|---|
| `fade` | alpha * e |
| `scale` | scale e about the box centre, alpha * min(1, 4e) |
| `pop` | scale 0.5 + 0.5 * backOut(e) (overshoots a little), alpha * min(1, 3e) |
| `slideleft` / `slideright` / `slideup` / `slidedown` | comes in from 0.3 of the canvas to the right / left / below / above, alpha * e |
| `bounce` | drops in from 0.4 of the canvas above with a bounce (bounceOut(u)), alpha * min(1, 5u) |
| `typewriter` | shows the first floor(n * e) characters of the text (line breaks do not count) |

Animations add to the item's fades, opacity and keyframes; they change the box
(scale, offset) the picture is placed in.

### Camera effects on a clip (`fx`)

```jsonc
"fx": [
  { "type": "shake", "t": 1.2, "dur": 1.0, "amount": 0.5, "speed": 8 },
  { "type": "punch", "t": 3.0, "dur": 0.6, "amount": 0.15 },
  { "type": "flash", "t": 4.5, "dur": 0.35, "amount": 1, "color": "#ffffff" }
]
```

On video and image items. `t` is item-local (it may be negative after a trim:
the effect keeps its place in the picture). `amount` 0..1.

- `shake`: the crop zooms in by 1 + 2.2a and moves by a smooth noise (three
  sines) times a, with a = 0.04 * amount, eased in and out over the first and
  last sixth. `speed` (0.5 .. 30, default 8) is how fast it shakes.
- `punch` (zoom punch): the crop zooms in by 1 + amount, quickly (first 20 %,
  `out` curve), then back (`inout`).
- `flash`: the picture is mixed towards `color`: up in the first 12 %, then down
  as (1 - u')². Only the item's own picture flashes (its alpha is kept).

Trimming the start moves the effects with the picture; splitting gives each half
the effects in its time; an effect wholly before 0 or after the end is dropped.

### Colour (`color`)

```jsonc
"color": { "look": "cinematic", "brightness": -0.03, "contrast": 1.18, "saturation": 0.82, "warmth": 0.18, "vignette": 0.35 }
```

On video and image items. `brightness` -1..1 (0), `contrast` 0..2 (1),
`saturation` 0..2 (1), `warmth` -1..1 (0), `vignette` 0..1 (0). `look` is a
label only: `vivid`, `cinematic`, `warm`, `cold`, `bw` or `custom`; the numbers
are what is drawn (the `set_look` op writes them).

| Look | brightness | contrast | saturation | warmth | vignette |
|---|---|---|---|---|---|
| `vivid` | 0.02 | 1.12 | 1.4 | 0.05 | 0 |
| `cinematic` | -0.03 | 1.18 | 0.82 | 0.18 | 0.35 |
| `warm` | 0.02 | 1.04 | 1.08 | 0.55 | 0.1 |
| `cold` | 0 | 1.06 | 0.92 | -0.55 | 0.1 |
| `bw` | 0 | 1.12 | 0 | 0 | 0.2 |

The order, on sRGB values 0..1:

1. per channel: v' = v * slope + intercept with slope = contrast * gain and
   intercept = (0.5 - 0.5 * contrast + 0.35 * brightness) * gain, where gain =
   1 + 0.18 * warmth for red, 1 - 0.18 * warmth for blue, 1 for green;
2. saturation around the BT.709 luma (0.2126, 0.7152, 0.0722);
3. vignette: multiply by 1 - 0.9 * vignette * smoothstep(0.3, 1, d), d = 0 in
   the centre of the picture and 1 in its corners (elliptical, follows the
   picture's shape).

### Freeze frame (`hold`)

A video item with `"hold": true` shows the single frame at its `in` for its
whole length: no sound, no speed, any length. The `freeze_frame` op makes one by
splitting the clip at a time and putting the frozen frame between the halves.

### Text: lower third and counter

Text items take a second line and an accent bar (a lower third):

```jsonc
"text": { "value": "Kymo", "sub": "Triple kill", "subSize": 0.034, "subColor": "#d9d9de", "accent": "#ff3b30", ... }
```

`sub` is drawn under the main text at `subSize` (fraction of the canvas short
side, default 0.55 * `size`) in `subColor`; `accent` draws a bar of that colour
on the left of the text. The `add_lower_third` op makes the usual style: bottom
left, dark rounded box, accent bar, slides in from the left and fades out.

A counter puts a number into the text:

```jsonc
"text": { "value": "Kills: {n}", "counter": { "on": true, "mode": "markers", "from": 0, "step": 1, "decimals": 0 } }
"counter": { "on": true, "mode": "keys", "keys": [ { "t": 0, "v": 0, "ease": "linear" }, { "t": 3, "v": 2500 } ], "decimals": 0 }
```

- `markers`: the value is `from + step * n`, n = the project markers from the
  item's start up to now. Splitting the item carries the value on (the right
  half's `from` grows by the markers in the left half).
- `keys`: the value runs from key to key, item-local `t`; the leaving key's
  `ease` shapes the run (`hold` jumps).
- `{n}` marks where the number goes (else it is added after the text);
  `decimals` 0..3.

### Shapes (`type: "shape"`)

```jsonc
{ "type": "shape", "track": "v2", "start": 2, "dur": 4, "box": { "x": 0.3, "y": 0.42, "w": 0.4, "h": 0.16 }, "fit": "fill",
  "shape": { "kind": "arrow",
             "stroke": { "on": true, "color": "#ff3b30", "width": 0.008 },
             "fill": { "on": false, "color": "#ff3b30", "opacity": 0.35 },
             "radius": 0.2,                                         // rect: corner radius, fraction of the short side of the box
             "line": { "x1": 0.05, "y1": 0.5, "x2": 0.95, "y2": 0.5 },   // line / arrow: ends, fractions of the box
             "head": 0.035,                                         // arrow head size, fraction of the canvas short side
             "draw": { "on": true, "dur": 0.6 } } }
```

`kind`: `rect`, `ellipse`, `line`, `arrow`. `stroke.width` is a fraction of the
canvas short side. `draw.on` draws the outline in over `draw.dur` seconds
(`inout` curve) from the item's start; the fill fades in with it. Shapes take
box / opacity keyframes, fades and animations like any visual item.

### Blur or pixelate a region (`type: "region"`)

```jsonc
{ "type": "region", "track": "v3", "start": 5, "dur": 3, "box": { "x": 0.05, "y": 0.05, "w": 0.25, "h": 0.2 },
  "region": { "mode": "pixelate", "amount": 24 } }
```

A region has no picture of its own: it blurs (`blur`, gaussian sigma =
`amount * canvas height / 1080`) or pixelates (`pixelate`, square blocks of
max(2, round(amount * canvas height / 1080 / 2) * 2) pixels on the canvas grid)
everything drawn below it (lower tracks, earlier items) inside its box. `amount`
1..200. The box takes keyframes to follow something that moves. Regions have no
fades, animation, colour or transition.

### Pictures over time (`seq`, engine input)

EditorEngineProject turns a text or shape that changes into an `image` item with
`seq: [{t, src}]`: item-local times at which the picture changes (sampled every
output frame, equal neighbours merged, at most 1200 pictures). The engine shows
each picture from its `t` until the next one.

An animated GIF or WebP `image` item becomes a `seq` too: EditorAnim.cs extracts
its frames once (PNGs with their transparency, cached by path + size + mtime in
`%LOCALAPPDATA%\SpartaClips\anim`, at most 1000 frames) and the frames repeat
over the item's `dur`. Each frame lasts its own delay; a delay under 11 ms counts
as 0.1 s (as browsers do). The preview decodes the same file with ImageDecoder
and uses the same rule. A still GIF / WebP stays a plain picture.

### Stickers (editor behaviour)

A photo added at the playhead (Add photo, Ctrl+V, a drop on the timeline, or the
preview's "On top" zone) while a video is under the playhead comes in as a
sticker: an ordinary `image` item with a `box` 35 % of the frame height in the
picture's own shape, centred (at most 90 % wide), its own `variants.phone.box`
(the same rule for the 9:16 frame), `dur` 3 and `anim` pop in (0.3 s) and out
(0.25 s), ease `linear` (the pop curve overshoots by itself), on the first free
video track above. With no video under the playhead
it is a full-frame photo for 5 s as before. Pasted pictures and pictures dropped
in from a browser are saved into the project's media folder
(`projects\<id>.assets`); copied picture files are used where they are.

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
