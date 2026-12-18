# Sparta Clips editor: project format and render contract (v1)

The editor screen (web/editor.js) produces a project as JSON. The render engine
(Services/Editor/EditorRender.cs) turns that JSON into one ffmpeg command. This
file is the contract between the two. Times are seconds (double). Paths are
absolute Windows paths.

## Project

```jsonc
{
  "version": 1,
  "canvas": { "w": 1920, "h": 1080, "fps": 60, "bg": "#000000" },   // w, h even
  "duration": 0,          // optional; 0 or missing = end of the last item
  "tracks": [             // ARRAY ORDER is the z-order of video tracks: first = bottom
    { "id": "v1", "kind": "video", "muted": false, "hidden": false },
    { "id": "v2", "kind": "video" },
    { "id": "a1", "kind": "audio", "muted": false }
  ],
  "items": [ /* see below */ ]
}
```

A `hidden` video track draws nothing. A `muted` track contributes no sound
(video tracks: the sound of their clips; audio tracks: everything on them).

## Visual items (on video tracks)

```jsonc
{
  "id": "i1", "track": "v1",
  "type": "video",                 // or "image"
  "src": "C:\\...\\clip.mp4",      // image: png / jpg / webp / bmp
  "start": 0.0,                    // position on the timeline
  "dur": 10.5,                     // length on the timeline (speed is always 1)
  "in": 2.0,                       // video only: where in the source it starts
  "crop": { "x": 0, "y": 0, "w": 1, "h": 1 },   // part of the SOURCE frame, as fractions
  "box":  { "x": 0, "y": 0, "w": 1, "h": 1 },   // where it goes on the CANVAS, as fractions
  "fit": "contain",                // "contain" | "cover" | "fill"
  "opacity": 1,
  "fadeIn": 0, "fadeOut": 0,       // seconds; picture alpha (and the clip's sound)
  "trans": { "type": "fade", "dur": 0.5 },      // optional, see Transitions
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
- Text and subtitles are NOT known to the engine. The editor screen draws each
  text item to a transparent full-canvas PNG and sends it as an `image` item with
  `box` = `{0,0,1,1}` and `fit` = `fill`.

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
  "start": 0, "dur": 30, "in": 0, "vol": 0.6, "fadeIn": 1, "fadeOut": 2 }
```

## Output

One MP4: H.264 video at the canvas size and fps (constant frame rate), AAC
stereo 48 kHz at 192 kb/s, `+faststart`, a keyframe at least every 2 seconds. All
sound is mixed without normalisation and passed through a limiter at 0.95 so loud
mixes do not clip. When the project has no sound at all, the file still has a
silent audio track.
