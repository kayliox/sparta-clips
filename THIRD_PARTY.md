# Third-party code

Parts of Sparta Clips are ported from other open-source projects. Their notices follow.

## FilmCraft

- Project: https://github.com/storytold/filmcraft
- License: MIT OR Apache-2.0 (used here under MIT)
- Ported parts:
  - `Services/Editor/EditorRender.Audio.cs`: music ducking. The voice-activity detection (RMS per 10 ms hop
    over a 50 ms window, short pauses bridged, short blips dropped) and the duck gain curve (ramp down before
    each region, back up after it) follow `crates/audio-dsp/src/ducking.rs` and
    `crates/engine/src/essential_sound.rs`.
  - `Services/Editor/EditorCaptions.cs`: grouping recognised words into caption items follows `caption_blocks`
    in `crates/edit/src/transcript.rs`.

```
MIT License

Copyright (c) 2026 ArtCraft Team and the FilmCraft contributors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## whisper.cpp (downloaded at run time, not bundled)

The caption transcriber downloads the whisper.cpp command-line build
(https://github.com/ggml-org/whisper.cpp, MIT License, Copyright (c) 2023-2026 The ggml authors) and the
`ggml-small-q5_1` Whisper model (OpenAI Whisper, MIT License) plus the Silero VAD model (MIT License) into
`%APPDATA%\SpartaClips\tools\whisper\` on first use.
