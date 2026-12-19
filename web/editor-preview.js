// Sparta Clips editor — live preview: composites the project in a <canvas> from <video>/<img> elements and the text
// renderer (same layout rules as the export), plays it in real time against one clock, and mixes the sound in Web
// Audio (clip sound through MediaElementSource; mic / chat / music as buffer sources, per CLAUDE.md invariant 5) with
// fades, mute / solo, ducking and a BS.1770 loudness meter. Also renders text PNGs for the export engine.
(function () {
  "use strict";
  const E = window.SCEd;
  const pv = E.pv = {
    canvas: null, ctx: null, playing: false, dirty: true, raf: 0,
    clock: { t0: 0, at: 0, rate: 1 },   // playing: T = t0 + (now - at) * rate
    proxy: true,                         // use 720p scrub proxies for playback when available
    quality: 1,                          // preview resolution scale (0.5 = half)
    onFrame: null,                       // (T) => void, after every drawn frame (timeline playhead, time readout)
  };
  const vids = new Map();     // item id -> { el, url, src, gain, node, want }
  const imgs = new Map();     // url -> HTMLImageElement
  const textCache = new Map();
  const urlCache = new Map(); // file path -> editormedia URL
  const proxyUrls = new Map(); // clip name -> proxy url ("" = none)

  // ── sources ──
  async function mediaUrl(path) {
    if (!path) return "";
    if (urlCache.has(path)) return urlCache.get(path);
    const u = E.native ? (await E.call("EditorMediaUrl", path)) || "" : "";
    urlCache.set(path, u); return u;
  }
  E.mediaUrl = mediaUrl;
  E.mediaUrlSync = (path) => urlCache.get(path) || "";
  // fullscreen plays the original files (full resolution) when pv.fsOriginals is on; back in the editor the proxies
  // return. The switch is seamless: the new source loads beside the old one and takes over on the same frame.
  pv.fullscreen = false; pv.fsOriginals = true;
  pv.setFullscreen = (on) => { pv.fullscreen = !!on; pv.dirty = true; ensureLoop(); };
  function clipSrcUrl(it) {
    if (pv.proxy && !(pv.fullscreen && pv.fsOriginals) && it.src) { const p = proxyUrls.get(it.src); if (p) return p; }
    if (it.clip && window.SC) return SC.clipUrl(it.clip);
    return urlCache.get(it.src) || "";
  }
  pv.clipSrcUrl = clipSrcUrl;
  // editing proxies (C# EditorProxy: ~960 px H.264, keyframe every 10 frames, ≤ 60 fps): playback and scrubbing use
  // them; the export always uses the originals. Keyed by the source path; the original plays until the proxy is ready.
  const _proxyProg = new Map();   // path -> 0..1 while building
  window.onEditorProxy = (path, url, p) => {
    if (url == null) { _proxyProg.set(path, Math.max(0, +p || 0)); pv.onProxy && pv.onProxy(); return; }
    _proxyProg.delete(path);
    proxyUrls.set(path, url || "");
    if (url) { for (const v of vids.values()) if (v.src === path) v.url = ""; pv.dirty = true; ensureLoop(); }
    pv.onProxy && pv.onProxy();
  };
  pv.requestProxy = async (path) => {
    if (!path || proxyUrls.has(path) || _proxyProg.has(path) || !E.native) return;
    _proxyProg.set(path, 0);
    const cached = await E.call("EditorCachedProxy", path);
    if (cached) { window.onEditorProxy(path, cached, 1); return; }
    pv.onProxy && pv.onProxy();
    E.bridge().EditorEnsureProxy(path);
  };
  pv.proxyState = (path) => proxyUrls.has(path) ? (proxyUrls.get(path) ? "ready" : "none") : _proxyProg.has(path) ? "building" : "off";
  /** Proxies still being built: [{path, p}] (the stage shows a quiet "Building preview" note). */
  pv.proxyBuilding = () => [..._proxyProg].map(([path, p]) => ({ path, p }));
  /** The <video> element behind a clip item (tests measure seek latency on it). */
  pv.videoEl = (id) => { const v = vids.get(id); return v ? v.el : null; };
  pv.usingProxy = (id) => { const v = vids.get(id); return !!(v && v.url && [...proxyUrls.values()].includes(v.url)); };

  function makeVideoEl(v) {
    const el = document.createElement("video");
    el.crossOrigin = "anonymous"; el.preload = "auto"; el.playsInline = true; el.disablePictureInPicture = true;
    el.addEventListener("seeked", () => { if (v.el === el) v.seeking = false; pv.dirty = true; ensureLoop(); });
    el.addEventListener("loadeddata", () => { pv.dirty = true; ensureLoop(); });
    el.addEventListener("error", () => { if (v.el === el) v.failed = true; else if (v.next && v.next.el === el) v.next.failed = true; pv.dirty = true; ensureLoop(); });
    return el;
  }
  function videoFor(it) {
    let v = vids.get(it.id);
    const want = clipSrcUrl(it);
    if (!want && it.src && !urlCache.has(it.src)) mediaUrl(it.src).then(() => { pv.dirty = true; ensureLoop(); });
    if (!v) {
      v = { el: null, url: "", clip: it.clip, src: it.src, seeking: false, node: null, gain: null, failed: false, next: null, noSwap: "" };
      v.el = makeVideoEl(v);
      vids.set(it.id, v);
    }
    if (want && v.url !== want) {
      if (v.url && !v.failed && v.el.readyState >= 2) {
        // a picture is showing: load the new source beside it, stepNext swaps it in on the right frame
        if ((!v.next || v.next.url !== want) && v.noSwap !== want) {
          dropNext(v);
          const el = makeVideoEl(v); el.muted = true; el.src = want; el.load();
          v.next = { el, url: want, seekTo: null, lead: 0.6, failed: false };
        }
      } else {
        dropNext(v);
        const t = v.el.currentTime;
        v.url = want; v.failed = false; v.el.src = want; v.el.load();
        if (t > 0) { try { v.el.currentTime = t; } catch {} }
      }
    } else if (v.next) dropNext(v);   // switched back before the new source took over
    return v;
  }
  function dropNext(v) {
    if (!v.next) return;
    try { v.next.el.removeAttribute("src"); v.next.el.load(); } catch {}
    v.next = null;
  }
  /** Brings a waiting source (v.next) to the playhead and swaps it in: while playing it waits, paused and decoded a
   *  little ahead, until the clock reaches that frame, so the picture never stops. */
  function stepNext(v, want, rate, running) {
    const n = v.next, half = 0.5 / E.fps();
    if (n.failed) { v.noSwap = n.url; dropNext(v); return; }   // the new source does not play here: keep the old one
    if (n.el.readyState < 1) return;
    if (!running) {
      if (n.seekTo == null || Math.abs(n.seekTo - want) > half) { n.seekTo = want; n.el.currentTime = want; return; }
      if (!n.el.seeking && n.el.readyState >= 2) swapNext(v, false, rate);
      return;
    }
    if (n.seekTo == null || want > n.seekTo + half) {   // not aimed yet, or the seek came too late: aim further ahead
      if (n.seekTo != null) n.lead = Math.min(4, n.lead * 1.6);
      n.seekTo = want + n.lead * Math.max(1, rate); n.el.currentTime = n.seekTo; return;
    }
    if (!n.el.seeking && n.el.readyState >= 2 && want >= n.seekTo - half) swapNext(v, true, rate);
  }
  function swapNext(v, play, rate) {
    const old = v.el, n = v.next; v.next = null;
    if (v.node) { try { v.node.disconnect(); } catch {} }
    if (v.gain) { try { v.gain.disconnect(); } catch {} }
    v.node = null; v.gain = null;
    n.el.muted = false;
    v.el = n.el; v.url = n.url; v.seeking = false; v.failed = false;
    if (play) { try { n.el.playbackRate = rate; } catch {} n.el.play().catch(() => {}); }
    try { old.pause(); old.removeAttribute("src"); old.load(); } catch {}
    pv.swaps = (pv.swaps || 0) + 1;
    pv.dirty = true;
  }
  function imgFor(url) {
    if (!url) return null;
    let im = imgs.get(url);
    if (!im) { im = new Image(); im.crossOrigin = "anonymous"; im.onload = () => { pv.dirty = true; ensureLoop(); }; im.src = url; imgs.set(url, im); }
    return im.complete && im.naturalWidth > 0 ? im : null;
  }
  /** The picture of an image item at item-local lt: an animated GIF / WebP shows its frame (looping), else the still. */
  function imageItemSrc(it, lt) {
    const u = urlCache.get(it.src);
    if (u === undefined) { mediaUrl(it.src).then(() => { pv.dirty = true; ensureLoop(); }); return null; }
    if (/\.(gif|webp)$/i.test(it.src || "")) {
      const a = animFor(u);
      if (a.state === "ready") return a.frames[animIndex(a, lt)];
    }
    return imgFor(u);
  }
  // ── animated GIF / WebP: every frame decoded once (ImageDecoder) with its delay; the same timing rule as the
  // export's frames (EditorAnim.cs): a delay under 11 ms plays for 0.1 s ──
  const anims = new Map();
  const ANIM_MAX_FRAMES = 1000, ANIM_MAX_PIXELS = 160e6;
  function animFor(url) {
    let a = anims.get(url);
    if (!a) { a = { state: "loading", frames: [], starts: [], total: 0 }; anims.set(url, a); loadAnim(url, a); }
    return a;
  }
  pv.animInfo = (path) => { const u = urlCache.get(path); const a = u && anims.get(u); return a ? { state: a.state, frames: a.frames.length, total: a.total, starts: a.starts.slice(0, 50) } : null; };
  async function loadAnim(url, a) {
    try {
      if (typeof ImageDecoder === "undefined") { a.state = "still"; return; }
      const res = await fetch(url); if (!res.ok) { a.state = "still"; return; }
      const type = /\.gif(\?|$)/i.test(url) ? "image/gif" : "image/webp";
      const dec = new ImageDecoder({ data: await res.arrayBuffer(), type });
      await dec.tracks.ready; await dec.completed;   // selectedTrack is null until the tracks are ready
      const tr = dec.tracks.selectedTrack;
      if (!tr || !tr.animated || tr.frameCount < 2) { dec.close(); a.state = "still"; return; }
      const n = Math.min(tr.frameCount, ANIM_MAX_FRAMES);
      let t = 0, scale = 1;
      for (let i = 0; i < n; i++) {
        const { image } = await dec.decode({ frameIndex: i, completeFramesOnly: true });
        if (i === 0) { const px = image.displayWidth * image.displayHeight * n; if (px > ANIM_MAX_PIXELS) scale = Math.sqrt(ANIM_MAX_PIXELS / px); }
        const opts = scale < 1 ? { resizeWidth: Math.max(2, Math.round(image.displayWidth * scale)), resizeHeight: Math.max(2, Math.round(image.displayHeight * scale)), resizeQuality: "high" } : undefined;
        const bm = await createImageBitmap(image, opts);
        let d = (image.duration || 0) / 1e6;
        image.close();
        if (!(d >= 0.011)) d = 0.1;
        bm.naturalWidth = bm.width; bm.naturalHeight = bm.height;
        a.frames.push(bm); a.starts.push(t); t += d;
      }
      dec.close();
      a.total = t; a.state = "ready";
      pv.dirty = true; ensureLoop();
    } catch (e) { console.warn("animated picture", e); a.state = "still"; }
  }
  /** The frame shown at item-local lt (looping), as the export's ffconcat list: the last frame that started. */
  function animIndex(a, lt) {
    if (a.frames.length < 2 || !(a.total > 0)) return 0;
    let m = Math.max(0, lt) % a.total;
    if (a.total - m < 1e-9) m = 0;
    let lo = 0, hi = a.starts.length - 1;
    while (lo < hi) { const mid = (lo + hi + 1) >> 1; if (a.starts[mid] <= m + 1e-9) lo = mid; else hi = mid - 1; }
    return lo;
  }

  // ── text ──
  /** Draws a text item into ctx inside the box (x, y, w, h) — the ONE text renderer (preview + export PNGs).
   *  unit = the canvas short side in the same pixels; hi = index of a word to highlight (captions). */
  E.drawTextBox = function (ctx, t, x, y, w, h, unit, hi, hiColor) {
    t = t || {};
    const size = Math.max(2, (+t.size || 0.075) * unit);
    const fam = JSON.stringify(t.font || "Segoe UI") + ", 'Segoe UI', sans-serif";
    const font = (t.italic ? "italic " : "") + (t.bold ? "700 " : "400 ") + size.toFixed(2) + "px " + fam;
    // lower-third template: a second, smaller line block (sub) and an accent bar on the left
    const sub = t.sub != null ? String(t.sub) : "", accent = t.accent ? String(t.accent) : "";
    const subSize = Math.max(2, (t.subSize != null ? +t.subSize : (+t.size || 0.075) * 0.55) * unit);
    const subFont = (t.italic ? "italic " : "") + "400 " + subSize.toFixed(2) + "px " + fam;
    ctx.save();
    ctx.font = font; ctx.textBaseline = "middle";
    const lineH = size * (+t.lineHeight || 1.15), subLineH = subSize * (+t.lineHeight || 1.15);
    const bg = t.bg || {}, bgOn = !!bg.on;
    const pad = bgOn ? (+bg.pad || 0.3) * size : 0;
    const barW = accent ? Math.max(2, size * 0.14) : 0, inset = accent ? barW + size * 0.45 : 0;
    const maxW = Math.max(10, w - pad * 2 - inset);
    let wi = 0;
    const wrap = (text) => {
      const out = [];
      String(text).replace(/\r/g, "").split("\n").forEach((para, pi) => {
        let cur = [], curS = "";
        for (const word of para.split(" ")) {
          const tryS = cur.length ? curS + " " + word : word;
          if (cur.length && ctx.measureText(tryS).width > maxW) { out.push({ s: curS, words: cur, wrap: true }); cur = [{ w: word, i: wi }]; curS = word; }
          else { cur.push({ w: word, i: wi }); curS = tryS; }
          wi++;
        }
        out.push({ s: curS, words: cur, wrap: false });
      });
      return out;
    };
    const lines = wrap(t.value == null ? "" : t.value);
    const widths = lines.map(l => ctx.measureText(l.s).width);
    let subLines = [], subWidths = [];
    if (sub) { ctx.font = subFont; subLines = wrap(sub); subWidths = subLines.map(l => ctx.measureText(l.s).width); ctx.font = font; }
    const totalH = lines.length * lineH + subLines.length * subLineH;
    const align = t.align || "center", valign = t.valign || "middle";
    const top = valign === "top" ? y + pad : valign === "bottom" ? y + h - pad - totalH : y + (h - totalH) / 2;
    const all = widths.concat(subWidths), maxLine = all.length ? Math.max(...all) : 0;
    const blockW = maxLine + inset;
    const bx0 = align === "left" ? x + pad : align === "right" ? x + w - pad - blockW : x + (w - blockW) / 2;
    const X = (lw) => bx0 + inset + (align === "left" ? 0 : align === "right" ? maxLine - lw : (maxLine - lw) / 2);
    if (bgOn && maxLine > 0) {
      ctx.fillStyle = rgba(bg.color || "#000000", bg.opacity == null ? 0.55 : +bg.opacity);
      const r = Math.min((+bg.radius || 0.25) * size, (totalH + pad * 1.2) / 2);
      roundRect(ctx, bx0 - pad, top - pad * 0.6, blockW + pad * 2, totalH + pad * 1.2, r); ctx.fill();
    }
    if (accent && totalH > 0) { ctx.fillStyle = accent; ctx.fillRect(bx0, top, barW, totalH); }
    // typewriter: the first "reveal" characters of the text (line breaks do not count, the space a wrap ate does)
    const shown = lines.map(l => [...l.s].length);
    if (t.reveal != null) {
      let left = Math.max(0, +t.reveal || 0);
      lines.forEach((l, i) => { const n = shown[i]; shown[i] = Math.min(n, left); left = Math.max(0, left - n - (l.wrap ? 1 : 0)); });
    }
    const cutS = (l, i) => shown[i] >= [...l.s].length ? l.s : [...l.s].slice(0, shown[i]).join("");
    const ol = t.outline || {}, sh = t.shadow || {};
    const drawLines = (mode, final) => {
      lines.forEach((l, i) => {
        const s = cutS(l, i);
        if (!s) return;
        const ly = top + i * lineH + lineH / 2;
        if (hi == null || mode === "stroke") { mode === "stroke" ? ctx.strokeText(s, X(widths[i]), ly) : ctx.fillText(s, X(widths[i]), ly); return; }
        let cx = X(widths[i]);
        l.words.forEach((wd, k) => {
          const ws = (k ? " " : "") + wd.w;
          ctx.fillStyle = wd.i === hi ? (hiColor || "#ffd23f") : (t.color || "#ffffff");
          ctx.fillText(ws, cx, ly); cx += ctx.measureText(ws).width;
        });
      });
      if (!subLines.length) return;
      ctx.save(); ctx.font = subFont;
      if (final) ctx.fillStyle = t.subColor || "#d9d9de";
      subLines.forEach((l, j) => {
        if (!l.s) return;
        const ly = top + lines.length * lineH + j * subLineH + subLineH / 2;
        mode === "stroke" ? ctx.strokeText(l.s, X(subWidths[j]), ly) : ctx.fillText(l.s, X(subWidths[j]), ly);
      });
      ctx.restore();
    };
    ctx.textAlign = "left";
    if (sh.on) {
      ctx.save();
      ctx.shadowColor = rgba(sh.color || "#000000", sh.opacity == null ? 0.6 : +sh.opacity);
      ctx.shadowBlur = (+sh.blur || 0.25) * size; ctx.shadowOffsetX = (+sh.x || 0.03) * size; ctx.shadowOffsetY = (+sh.y || 0.05) * size;
      ctx.fillStyle = rgba(sh.color || "#000000", sh.opacity == null ? 0.6 : +sh.opacity);
      drawLines("fill", false);
      ctx.restore();
    }
    if (ol.on) { ctx.lineJoin = "round"; ctx.miterLimit = 2; ctx.strokeStyle = ol.color || "#000000"; ctx.lineWidth = (+ol.width || 0.1) * size * 2; drawLines("stroke", false); }
    ctx.fillStyle = t.color || "#ffffff";
    drawLines("fill", true);
    ctx.restore();
  };
  /** A shape into ctx at (x, y), box bw x bh: fill (fading in with the drawing), stroke, arrow head (mirror of
   *  EditorEngineProject.DrawShape). s = the shape with its draw-on progress "p". */
  E.drawShape = function (ctx, s, x, y, bw, bh, unit) {
    const p = s.p == null ? 1 : +s.p;
    const g = E.fx.shape(s, bw, bh, unit, p);
    ctx.save(); ctx.translate(x, y);
    const fill = s.fill;
    if (g.closed && fill && fill.on === true && p > 0) {
      const full = E.fx.shape(s, bw, bh, unit, 1);
      ctx.beginPath(); full.path.forEach((q, i) => i ? ctx.lineTo(q[0], q[1]) : ctx.moveTo(q[0], q[1])); ctx.closePath();
      ctx.fillStyle = rgba(fill.color || "#ffffff", (fill.opacity == null ? 0.35 : +fill.opacity) * Math.min(1, p)); ctx.fill();
    }
    if (g.width > 0 && g.path.length >= 2) {
      ctx.strokeStyle = (s.stroke && s.stroke.color) || "#ffffff"; ctx.lineWidth = g.width; ctx.lineJoin = "round"; ctx.lineCap = "round";
      ctx.beginPath(); g.path.forEach((q, i) => i ? ctx.lineTo(q[0], q[1]) : ctx.moveTo(q[0], q[1]));
      if (g.closed && p >= 1) ctx.closePath();
      ctx.stroke();
      if (g.head) { ctx.beginPath(); g.head.forEach((q, i) => i ? ctx.lineTo(q[0], q[1]) : ctx.moveTo(q[0], q[1])); ctx.stroke(); }
    }
    ctx.restore();
  };
  function roundRect(ctx, x, y, w, h, r) {
    r = Math.max(0, Math.min(r, w / 2, h / 2));
    ctx.beginPath(); ctx.moveTo(x + r, y); ctx.arcTo(x + w, y, x + w, y + h, r); ctx.arcTo(x + w, y + h, x, y + h, r);
    ctx.arcTo(x, y + h, x, y, r); ctx.arcTo(x, y, x + w, y, r); ctx.closePath();
  }
  E.roundRect = roundRect;
  function rgba(hex, a) {
    let s = String(hex || "#000").replace("#", ""); if (s.length === 3) s = s.split("").map(c => c + c).join("");
    const n = parseInt(s.slice(0, 6), 16) || 0;
    return "rgba(" + ((n >> 16) & 255) + "," + ((n >> 8) & 255) + "," + (n & 255) + "," + (a == null ? 1 : a) + ")";
  }
  E.rgba = rgba;
  // A caption cue as a text item (mirror of EditorEngineProject.CaptionAsText).
  E.captionAsText = (style, txt) => {
    style = style || {};
    // key-for-key the same object as C# (DefaultTextStyle + the style), so the PNG cache keys match
    const text = {
      value: txt, font: style.font || "Segoe UI", size: style.size == null ? 0.055 : +style.size, bold: style.bold !== false, italic: false,
      color: style.color || "#ffffff", align: style.align || "center", valign: "middle", lineHeight: 1.15,
      outline: style.outline || { on: true, color: "#000000", width: 0.1 },
      bg: style.bg || { on: false, color: "#000000", opacity: 0.55, pad: 0.3, radius: 0.25 }, shadow: { on: false },
    };
    const x = style.pos && style.pos.x != null ? +style.pos.x : 0.5, y = style.pos && style.pos.y != null ? +style.pos.y : 0.86;
    const w = 0.9, h = Math.min(0.4, (+style.size || 0.055) * 3.2);
    return { text, box: { x: Math.max(-0.5, Math.min(1, x - w / 2)), y: Math.max(-0.5, Math.min(1, y - h / 2)), w, h } };
  };
  function textBitmap(t, bw, bh, unit, hi, hiColor) {
    const key = JSON.stringify(t) + "|" + bw + "|" + bh + "|" + unit + "|" + hi;
    let c = textCache.get(key);
    if (c) { textCache.delete(key); textCache.set(key, c); return c; }   // LRU bump
    c = document.createElement("canvas"); c.width = Math.max(2, Math.ceil(bw)); c.height = Math.max(2, Math.ceil(bh));
    E.drawTextBox(c.getContext("2d"), t, 0, 0, c.width, c.height, unit, hi, hiColor);
    textCache.set(key, c);
    if (textCache.size > 160) textCache.delete(textCache.keys().next().value);
    return c;
  }

  // ── geometry (mirror of EditorRender.Geometry) ──
  function placement(srcW, srcH, crop, box, fit, W, H) {
    const cx0 = clamp01(crop.x) * srcW, cy0 = clamp01(crop.y) * srcH;
    let cx1 = clamp01(crop.x + crop.w) * srcW, cy1 = clamp01(crop.y + crop.h) * srcH;
    let sx = cx0, sy = cy0, sw = cx1 - cx0, sh = cy1 - cy0;
    if (sw < 1 || sh < 1) { sx = 0; sy = 0; sw = srcW; sh = srcH; }
    const bx = box.x * W, by = box.y * H, bw = box.w * W, bh = box.h * H;
    if (bw < 1 || bh < 1) return null;
    if (fit === "fill") return { sx, sy, sw, sh, dx: bx, dy: by, dw: bw, dh: bh };
    if (fit === "cover") {
      const s = Math.max(bw / sw, bh / sh), nW = bw / s, nH = bh / s;
      return { sx: sx + (sw - nW) / 2, sy: sy + (sh - nH) / 2, sw: nW, sh: nH, dx: bx, dy: by, dw: bw, dh: bh };
    }
    const s = Math.min(bw / sw, bh / sh), dw = sw * s, dh = sh * s;
    return { sx, sy, sw, sh, dx: bx + (bw - dw) / 2, dy: by + (bh - dh) / 2, dw, dh };
  }
  const clamp01 = (v) => Math.max(0, Math.min(1, +v || 0));
  pv.placement = placement;

  // ── which items are on screen at T ──
  function trackIndex(id) { return E.tracks().findIndex(t => t.id === id); }
  function activeVisuals(T, variant) {
    const out = [];
    for (const it of E.items()) {
      if (!E.isVisual(it) || T < it.start || T >= E.end(it)) continue;
      const tr = E.track(it.track); if (!tr || tr.hidden || it.hidden) continue;   // a hidden item draws nothing (as the export)
      if (it.variants && it.variants[variant || E.variant] && it.variants[variant || E.variant].hidden) continue;
      out.push(it);
    }
    out.sort((a, b) => (trackIndex(a.track) - trackIndex(b.track)) || (a.start - b.start) || (a.__i - b.__i));
    return out;
  }
  pv.activeVisuals = activeVisuals;

  // ── drawing ──
  /** Draw one item at T into ctx (canvas W x H); returns false when its picture is not ready. */
  function drawItem(ctx, it, T, W, H, variant, alphaMul) {
    const lt = T - it.start;
    const g = E.geom(it, lt, variant);
    if (g.hidden) return true;
    const k = E.kind(it);
    if (k === "region") return true;   // drawn by compose (it changes what lies below it)
    // effects pack: in / out animation (box + alpha), camera shake / zoom punch (crop), as EditorRender.Place
    const st = it.anim ? E.fx.anim(it.anim, lt, +it.dur || 0) : null;
    if (st && E.fx.animMoves(it.anim)) g.box = E.fx.animBox(g.box, st);
    if (it.fx && (k === "video" || k === "image")) g.crop = E.fx.cameraCrop(it.fx, lt, g.crop);
    let a = g.opacity * (st ? st.alpha : 1) * E.fadeAlpha(it, lt) * (alphaMul == null ? 1 : alphaMul);
    // the area the picture covers (a transition runs inside the union of both pictures, as the export's layer);
    // a moving picture covers the union of its places over its whole life (as EditorRender.AnimGeometry)
    const moves = (it.anim && E.fx.animMoves(it.anim)) || ((k === "video" || k === "image") && E.fx.cameraMoves(it.fx)) || hasKfMotion(it);
    _lastRect = g.auto === "blur" ? { x: 0, y: 0, w: W, h: H } : null;
    if (a <= 0.002) return true;
    let src = null, sw = 0, sh = 0;
    if (k === "video") {
      const v = videoFor(it);
      if (v.el.readyState >= 2) { src = v.el; sw = v.el.videoWidth; sh = v.el.videoHeight; }
      else return false;
    } else if (k === "image") {
      const im = imageItemSrc(it, lt); if (!im) return false;
      src = im; sw = im.naturalWidth; sh = im.naturalHeight;
    } else if (k === "text" || k === "shape") {
      // drawn at the item's own box size (as the export's pictures), then laid into the (animated / keyframed) box
      const ov = it.variants && it.variants[variant || E.variant];
      const base = (ov && ov.box) || it.box || { x: 0.1, y: 0.72, w: 0.8, h: 0.16 };
      const bw = Math.max(2, Math.round(base.w * W)), bh = Math.max(2, Math.round(base.h * H));
      const dw = g.box.w * W, dh = g.box.h * H;
      if (dw < 1 || dh < 1) return true;
      if (!_lastRect) _lastRect = moves ? motionRect(it, W, H, variant, 0, 0, k) : clipRect(g.box.x * W, g.box.y * H, dw, dh, W, H);
      const unit = Math.min(W, H);
      src = k === "text" ? textBitmap(E.fx.textAt(it, lt), bw, bh, unit) : shapeBitmap(shapeAt(it, lt), bw, bh, unit);
      ctx.save(); ctx.globalAlpha = Math.min(1, a);
      ctx.drawImage(src, 0, 0, src.width, src.height, g.box.x * W, g.box.y * H, dw, dh);
      ctx.restore();
      return true;
    }
    if (!src || sw < 2 || sh < 2) return false;
    const col = E.fx.color(it.color), fl = it.fx ? E.fx.flash(it.fx, lt) : { a: 0 };
    if (g.auto === "blur") {
      const pb = placement(sw, sh, g.crop, { x: 0, y: 0, w: 1, h: 1 }, "cover", W, H);
      if (pb) {
        ctx.save(); ctx.globalAlpha = Math.min(1, a * 0.55);
        ctx.filter = (col ? colorFilter(col) + " " : "") + "blur(" + Math.round(Math.min(W, H) * 0.03) + "px)";
        ctx.drawImage(src, pb.sx, pb.sy, pb.sw, pb.sh, pb.dx, pb.dy, pb.dw, pb.dh); ctx.restore();
      }
    }
    const p = placement(sw, sh, g.crop, g.box, g.fit, W, H);
    if (!p) return true;
    if (!_lastRect) _lastRect = moves ? motionRect(it, W, H, variant, sw, sh, k) : clipRect(p.dx, p.dy, p.dw, p.dh, W, H);
    if (col || fl.a > 1e-4) return drawGraded(ctx, it, src, p, a, col, fl, W, H);
    ctx.save(); ctx.globalAlpha = Math.min(1, a);
    if (it.blur > 0) ctx.filter = "blur(" + (it.blur / 1080 * H).toFixed(1) + "px)";
    ctx.drawImage(src, p.sx, p.sy, p.sw, p.sh, p.dx, p.dy, p.dw, p.dh);
    ctx.restore();
    return true;
  }
  pv.drawItem = drawItem;
  let _lastRect = null;
  function clipRect(x, y, w, h, W, H) {
    const x0 = Math.max(0, x), y0 = Math.max(0, y), x1 = Math.min(W, x + w), y1 = Math.min(H, y + h);
    return x1 - x0 < 1 || y1 - y0 < 1 ? null : { x: x0, y: y0, w: x1 - x0, h: y1 - y0 };
  }
  function hasKfMotion(it) {
    if (!it.kf) return false;
    return ["box", "crop", "opacity"].some(p => {
      const a = it.kf[p];
      if (!a || a.length < 2) return false;
      const s = (k) => p === "opacity" ? String(+k.v) : [k.x, k.y, k.w, k.h].map(Number).join(",");
      return a.some(k => s(k) !== s(a[0]));
    });
  }
  /** Union of a moving item's places over every frame of its life (cached per project revision). */
  const _motionCache = new Map();
  function motionRect(it, W, H, variant, sw, sh, k) {
    const key = [it.id, E.rev, W, H, variant || E.variant, sw, sh].join("|");
    if (_motionCache.has(key)) return _motionCache.get(key);
    const fps = E.fps(), n = Math.max(1, Math.round((+it.dur || 0) * fps)), step = Math.max(1, Math.floor(n / 600));
    let r = null;
    for (let f = 0; f < n; f += step) {
      const lt = f / fps, g = E.geom(it, lt, variant);
      const st = it.anim ? E.fx.anim(it.anim, lt, +it.dur || 0) : null;
      let box = g.box; if (st && E.fx.animMoves(it.anim)) box = E.fx.animBox(box, st);
      let q;
      if (k === "text" || k === "shape") q = { x: box.x * W, y: box.y * H, w: box.w * W, h: box.h * H };
      else {
        const crop = it.fx ? E.fx.cameraCrop(it.fx, lt, g.crop) : g.crop;
        const p = placement(sw, sh, crop, box, g.fit, W, H); if (!p) continue;
        q = { x: p.dx, y: p.dy, w: p.dw, h: p.dh };
      }
      if (q.w > 0 && q.h > 0) r = unionRect(r, q);
    }
    r = r ? clipRect(r.x, r.y, r.w, r.h, W, H) : null;
    if (_motionCache.size > 64) _motionCache.clear();
    _motionCache.set(key, r);
    return r;
  }
  /** Union of two rects (either may be null). */
  function unionRect(a, b) {
    if (!a) return b; if (!b) return a;
    const x0 = Math.min(a.x, b.x), y0 = Math.min(a.y, b.y);
    return { x: x0, y: y0, w: Math.max(a.x + a.w, b.x + b.w) - x0, h: Math.max(a.y + a.h, b.y + b.h) - y0 };
  }

  // ── effects pack: shapes, colour, flash, regions (mirrors of EditorRender.Effects / EditorEngineProject) ──
  /** The shape an item shows at lt: its settings + the draw-on progress p (quantised as the export's pictures). */
  function shapeAt(it, lt) {
    const s = it.shape || { kind: "rect" };
    return Object.assign({}, s, { p: E.fx.quantProgress(E.fx.drawProgress(s, lt)) });
  }
  pv.shapeAt = shapeAt;
  function shapeBitmap(s, bw, bh, unit) {
    const key = "shape|" + JSON.stringify(s) + "|" + bw + "|" + bh + "|" + unit;
    let c = textCache.get(key);
    if (c) { textCache.delete(key); textCache.set(key, c); return c; }
    c = document.createElement("canvas"); c.width = Math.max(2, Math.ceil(bw)); c.height = Math.max(2, Math.ceil(bh));
    E.drawShape(c.getContext("2d"), s, 0, 0, c.width, c.height, unit);
    textCache.set(key, c);
    if (textCache.size > 160) textCache.delete(textCache.keys().next().value);
    return c;
  }

  // colour: one SVG filter per setting (per-channel slope / intercept, then the saturation matrix, in sRGB values
  // like the engine's lutrgb + colorchannelmixer)
  const SVGNS = "http://www.w3.org/2000/svg";
  const _filters = new Map(); let _svg = null, _filterN = 0;
  function colorFilter(col) {
    const per = Math.abs(col.b) > 1e-6 || Math.abs(col.c - 1) > 1e-6 || Math.abs(col.w) > 1e-6, sat = Math.abs(col.s - 1) > 1e-6;
    if (!per && !sat) return "";
    const key = [col.b, col.c, col.s, col.w].map(v => v.toFixed(4)).join(",");
    let id = _filters.get(key);
    if (!id) {
      if (!_svg) {
        _svg = document.createElementNS(SVGNS, "svg"); _svg.setAttribute("aria-hidden", "true");
        _svg.style.cssText = "position:absolute;width:0;height:0;overflow:hidden;pointer-events:none";
        document.body.appendChild(_svg);
      }
      id = "scfx" + (++_filterN);
      const f = document.createElementNS(SVGNS, "filter");
      f.setAttribute("id", id); f.setAttribute("color-interpolation-filters", "sRGB");
      f.setAttribute("x", "0"); f.setAttribute("y", "0"); f.setAttribute("width", "1"); f.setAttribute("height", "1");
      if (per) {
        const ct = document.createElementNS(SVGNS, "feComponentTransfer");
        ["R", "G", "B"].forEach((ch, i) => {
          const q = E.fx.channel(col, i), fn = document.createElementNS(SVGNS, "feFunc" + ch);
          fn.setAttribute("type", "linear"); fn.setAttribute("slope", String(q.slope)); fn.setAttribute("intercept", String(q.icept));
          ct.appendChild(fn);
        });
        f.appendChild(ct);
      }
      if (sat) {
        const m = E.fx.satMatrix(col.s), cm = document.createElementNS(SVGNS, "feColorMatrix");
        cm.setAttribute("type", "matrix");
        cm.setAttribute("values", [m[0], m[1], m[2], 0, 0, m[3], m[4], m[5], 0, 0, m[6], m[7], m[8], 0, 0, 0, 0, 0, 1, 0].join(" "));
        f.appendChild(cm);
      }
      _svg.appendChild(f); _filters.set(key, id);
      if (_filters.size > 64) { const [k0, id0] = _filters.entries().next().value; _filters.delete(k0); const old = _svg.querySelector("#" + id0); if (old) old.remove(); }
    }
    return "url(#" + id + ")";
  }
  pv.colorFilter = colorFilter;
  let _fxLayer = null;
  function fxLayer(w, h) {
    if (!_fxLayer) _fxLayer = document.createElement("canvas");
    if (_fxLayer.width < w || _fxLayer.height < h) { _fxLayer.width = Math.max(_fxLayer.width, w); _fxLayer.height = Math.max(_fxLayer.height, h); }
    const x = _fxLayer.getContext("2d"); x.setTransform(1, 0, 0, 1, 0, 0); x.globalAlpha = 1; x.globalCompositeOperation = "source-over"; x.filter = "none";
    x.clearRect(0, 0, w, h); return _fxLayer;
  }
  /** A picture with colour (brightness, contrast, saturation, warmth, vignette) and / or a flash, drawn through a
   *  layer the size of its visible part (as EditorRender: colour, vignette, then the flash on the picture's alpha). */
  function drawGraded(ctx, it, src, p, a, col, fl, W, H) {
    const x0 = Math.max(0, Math.floor(p.dx)), y0 = Math.max(0, Math.floor(p.dy));
    const x1 = Math.min(W, Math.ceil(p.dx + p.dw)), y1 = Math.min(H, Math.ceil(p.dy + p.dh));
    const w = x1 - x0, h = y1 - y0;
    if (w < 1 || h < 1) return true;
    const L = fxLayer(w, h), lc = L.getContext("2d");
    let filt = col ? colorFilter(col) : "";
    if (it.blur > 0) filt += " blur(" + (it.blur / 1080 * H).toFixed(1) + "px)";
    lc.filter = filt.trim() || "none";
    lc.drawImage(src, p.sx, p.sy, p.sw, p.sh, p.dx - x0, p.dy - y0, p.dw, p.dh);
    lc.filter = "none";
    if (col && col.v > 1e-6) {
      // d = 0 in the picture's centre, 1 in its corners (an ellipse over the whole picture, also its off-canvas part)
      lc.save();
      lc.beginPath(); lc.rect(0, 0, w, h); lc.clip();
      lc.globalCompositeOperation = "multiply";
      lc.translate(p.dx + p.dw / 2 - x0, p.dy + p.dh / 2 - y0); lc.scale(p.dw / 2, p.dh / 2);
      const gr = lc.createRadialGradient(0, 0, 0, 0, 0, Math.SQRT2);
      for (let i = 0; i <= 24; i++) { const d = i / 24, v = Math.round(255 * E.fx.vignetteAt(col.v, d)); gr.addColorStop(d, "rgb(" + v + "," + v + "," + v + ")"); }
      lc.fillStyle = gr; lc.fillRect(-1.5, -1.5, 3, 3);
      lc.restore();
      // multiply leaves every pixel opaque: put the picture's own alpha back
      lc.save(); lc.globalCompositeOperation = "destination-in";
      lc.drawImage(src, p.sx, p.sy, p.sw, p.sh, p.dx - x0, p.dy - y0, p.dw, p.dh);
      lc.restore();
    }
    if (fl.a > 1e-4) {
      lc.save(); lc.globalCompositeOperation = "source-atop"; lc.globalAlpha = Math.min(1, fl.a);
      lc.fillStyle = fl.color || "#ffffff"; lc.fillRect(0, 0, w, h); lc.restore();
    }
    ctx.save(); ctx.globalAlpha = Math.min(1, a);
    ctx.drawImage(L, 0, 0, w, h, x0, y0, w, h);
    ctx.restore();
    return true;
  }

  /** A blur / pixelate region: what is on ctx so far, blurred or pixelated inside the item's (keyframable) box. */
  let _regA = null, _regB = null;
  function drawRegion(ctx, it, T, W, H, variant) {
    const g = E.geom(it, T - it.start, variant);
    if (g.hidden) return;
    const b = g.box, cl = (v, m) => Math.max(0, Math.min(m, v));
    const x0 = cl(b.x * W, W), y0 = cl(b.y * H, H), x1 = cl((b.x + b.w) * W, W), y1 = cl((b.y + b.h) * H, H);
    if (x1 - x0 < 1 || y1 - y0 < 1) return;
    const rg = it.region || {}, pix = String(rg.mode || "blur").toLowerCase() === "pixelate";
    const amt = Math.max(1, Math.min(200, rg.amount == null ? (pix ? 24 : 18) : +rg.amount || 1));
    const outH = E.canvasSize(variant).h;
    const src = ctx.canvas;
    ctx.save();
    ctx.beginPath(); ctx.rect(x0, y0, x1 - x0, y1 - y0); ctx.clip();
    if (pix) {
      // blocks on the canvas grid, as the export (block size rounded to even output pixels)
      const blkOut = Math.max(2, Math.round(amt * outH / 1080 / 2) * 2), blk = blkOut * H / outH;
      const gx0 = Math.floor(x0 / blk) * blk, gy0 = Math.floor(y0 / blk) * blk;
      const nx = Math.max(1, Math.ceil((x1 - gx0) / blk - 1e-6)), ny = Math.max(1, Math.ceil((y1 - gy0) / blk - 1e-6));
      if (!_regA) _regA = document.createElement("canvas");
      _regA.width = nx; _regA.height = ny;
      const sc = _regA.getContext("2d");
      sc.imageSmoothingEnabled = true; sc.imageSmoothingQuality = "high";
      const sw = Math.min(nx * blk, W - gx0), sh = Math.min(ny * blk, H - gy0);
      sc.drawImage(src, gx0, gy0, sw, sh, 0, 0, sw / blk, sh / blk);
      ctx.imageSmoothingEnabled = false;
      ctx.drawImage(_regA, 0, 0, sw / blk, sh / blk, gx0, gy0, sw, sh);
    } else {
      const sigma = Math.min(300, amt * outH / 1080) * H / outH, m = Math.ceil(3 * sigma);
      const wx0 = Math.max(0, Math.floor(x0 - m)), wy0 = Math.max(0, Math.floor(y0 - m));
      const wx1 = Math.min(W, Math.ceil(x1 + m)), wy1 = Math.min(H, Math.ceil(y1 + m));
      const ww = wx1 - wx0, wh = wy1 - wy0, pw = ww + 2 * m, ph = wh + 2 * m;
      if (!_regB) _regB = document.createElement("canvas");
      _regB.width = pw; _regB.height = ph;
      const rc = _regB.getContext("2d");
      rc.drawImage(src, wx0, wy0, ww, wh, m, m, ww, wh);
      // the outermost rows / columns stretched outwards: the blur sees clamped edges (no dark rim at the frame edge)
      rc.drawImage(_regB, m, m, ww, 1, m, 0, ww, m);
      rc.drawImage(_regB, m, m + wh - 1, ww, 1, m, m + wh, ww, m);
      rc.drawImage(_regB, m, 0, 1, ph, 0, 0, m, ph);
      rc.drawImage(_regB, m + ww - 1, 0, 1, ph, m + ww, 0, m, ph);
      ctx.filter = "blur(" + sigma.toFixed(2) + "px)";
      ctx.drawImage(_regB, wx0 - m, wy0 - m);
    }
    ctx.restore();
  }
  pv.drawRegion = drawRegion;

  let layerA = null, layerB = null;
  function layer(n, W, H) {
    let c = n === 0 ? layerA : layerB;
    if (!c) { c = document.createElement("canvas"); if (n === 0) layerA = c; else layerB = c; }
    if (c.width !== W || c.height !== H) { c.width = W; c.height = H; }
    const x = c.getContext("2d"); x.clearRect(0, 0, W, H); return c;
  }
  // xfade look-alikes (p = 0 → all A, 1 → all B)
  function transition(ctx, type, A, B, p, W, H) {
    const draw = (c, alpha) => { ctx.save(); ctx.globalAlpha = alpha; ctx.drawImage(c, 0, 0); ctx.restore(); };
    const clip = (fn, c) => { ctx.save(); ctx.beginPath(); fn(); ctx.clip(); ctx.drawImage(c, 0, 0); ctx.restore(); };
    switch (type) {
      case "fadeblack": case "fadewhite": {
        const col = type === "fadeblack" ? "#000" : "#fff";
        if (p < 0.5) { draw(A, 1); ctx.save(); ctx.globalAlpha = p * 2; ctx.fillStyle = col; ctx.fillRect(0, 0, W, H); ctx.restore(); }
        else { draw(B, 1); ctx.save(); ctx.globalAlpha = (1 - p) * 2; ctx.fillStyle = col; ctx.fillRect(0, 0, W, H); ctx.restore(); }
        return;
      }
      case "wipeleft": draw(A, 1); clip(() => ctx.rect(W * (1 - p), 0, W * p, H), B); return;
      case "wiperight": draw(A, 1); clip(() => ctx.rect(0, 0, W * p, H), B); return;
      case "wipeup": draw(A, 1); clip(() => ctx.rect(0, H * (1 - p), W, H * p), B); return;
      case "wipedown": draw(A, 1); clip(() => ctx.rect(0, 0, W, H * p), B); return;
      case "slideleft": ctx.drawImage(A, -W * p, 0); ctx.drawImage(B, W * (1 - p), 0); return;
      case "slideright": ctx.drawImage(A, W * p, 0); ctx.drawImage(B, -W * (1 - p), 0); return;
      case "slideup": ctx.drawImage(A, 0, -H * p); ctx.drawImage(B, 0, H * (1 - p)); return;
      case "slidedown": ctx.drawImage(A, 0, H * p); ctx.drawImage(B, 0, -H * (1 - p)); return;
      case "circleopen": { draw(A, 1); const r = Math.hypot(W, H) / 2 * p; clip(() => ctx.arc(W / 2, H / 2, r, 0, Math.PI * 2), B); return; }
      case "circleclose": { draw(B, 1); const r = Math.hypot(W, H) / 2 * (1 - p); clip(() => ctx.arc(W / 2, H / 2, r, 0, Math.PI * 2), A); return; }
      case "zoomin": {
        const s = 1 + p * 0.6; ctx.save(); ctx.globalAlpha = 1 - p; ctx.translate(W / 2, H / 2); ctx.scale(s, s); ctx.drawImage(A, -W / 2, -H / 2); ctx.restore();
        draw(B, p); return;
      }
      // effects pack (mirrors of EditorRender.FlashTrans / GlitchTrans / WhipPan)
      case "flash": {
        draw(p < 0.5 ? A : B, 1);
        ctx.save(); ctx.globalAlpha = Math.max(0, 1 - Math.abs(1 - 2 * p)); ctx.fillStyle = "#fff"; ctx.fillRect(0, 0, W, H); ctx.restore();
        return;
      }
      case "glitch": {
        const n = E.fx.GLITCH_SLICES, steps = E.fx.GLITCH_STEPS, gi = 1 - Math.abs(1 - 2 * p);
        const s = Math.min(steps - 1, Math.floor(p * steps));
        const row = (i) => i >= n ? H : Math.round(i * H / n / 2) * 2;
        for (let i = 0; i < n; i++) {
          const y0 = row(i), y1 = row(i + 1);
          if (y1 - y0 < 1) continue;
          const src = p > 0.5 + 0.35 * gi * E.fx.rnd(i + 31, s) ? B : A;
          const d = Math.round(0.09 * W * gi * E.fx.rnd(i, s)), dx = ((d % W) + W) % W;
          ctx.drawImage(src, 0, y0, W, y1 - y0, dx, y0, W, y1 - y0);
          if (dx > 0) ctx.drawImage(src, 0, y0, W, y1 - y0, dx - W, y0, W, y1 - y0);
        }
        return;
      }
      case "whippan": {
        const e = p < 0.5 ? 4 * p * p * p : 1 - Math.pow(-2 * p + 2, 3) / 2, off = W * e;
        const S = whipLayer(0, W, H), sc = S.getContext("2d");
        sc.drawImage(A, -off, 0); sc.drawImage(B, W - off, 0);
        ctx.drawImage(S, 0, 0);
        const k = Math.sin(Math.PI * p);
        if (k > 0.004) {
          // horizontal blur (sigma 2 % of the width): a weighted sum of shifted copies
          const sigma = Math.max(2, 0.02 * W), Bl = whipLayer(1, W, H), bc = Bl.getContext("2d");
          const taps = 13, wts = [];
          for (let j = 0; j < taps; j++) { const x = (j - (taps - 1) / 2) * (2.5 * sigma / ((taps - 1) / 2)); wts.push({ x, w: Math.exp(-x * x / (2 * sigma * sigma)) }); }
          const sum = wts.reduce((q, t) => q + t.w, 0);
          bc.globalCompositeOperation = "lighter";
          for (const t of wts) {
            bc.globalAlpha = t.w / sum; bc.drawImage(S, t.x, 0);
            // the gap the shift opens is filled with the edge column (clamped edges, as the engine's blur)
            if (t.x > 0) bc.drawImage(S, 0, 0, 1, H, 0, 0, t.x, H);
            else if (t.x < 0) bc.drawImage(S, W - 1, 0, 1, H, W + t.x, 0, -t.x, H);
          }
          bc.globalCompositeOperation = "source-over"; bc.globalAlpha = 1;
          ctx.save(); ctx.globalAlpha = k; ctx.drawImage(Bl, 0, 0); ctx.restore();
        }
        return;
      }
      default: draw(A, 1 - p); draw(B, p); return;   // fade, dissolve
    }
  }
  let _sub = [null, null, null];
  function subLayer(n, W, H) {
    let c = _sub[n];
    if (!c) { c = document.createElement("canvas"); _sub[n] = c; }
    if (c.width !== W || c.height !== H) { c.width = W; c.height = H; }
    const x = c.getContext("2d"); x.clearRect(0, 0, W, H); return c;
  }
  let _whip = [null, null];
  function whipLayer(n, W, H) {
    let c = _whip[n];
    if (!c) { c = document.createElement("canvas"); _whip[n] = c; }
    if (c.width !== W || c.height !== H) { c.width = W; c.height = H; }
    const x = c.getContext("2d"); x.clearRect(0, 0, W, H); return c;
  }

  /** Composite the project at T into ctx (W x H). Returns true when every picture was ready. */
  function compose(ctx, T, W, H, variant) {
    ctx.save();
    ctx.fillStyle = (E.P && E.P.canvas.bg) || "#000"; ctx.fillRect(0, 0, W, H);
    let ready = true;
    const list = activeVisuals(T, variant);
    const asA = new Set();
    for (const it of list) if (it.trans && T - it.start < it.trans.dur) { const a = E.transFrom(it); if (a) asA.add(a.id); }
    for (const it of list) {
      if (E.kind(it) === "region") { drawRegion(ctx, it, T, W, H, variant); continue; }
      if (asA.has(it.id)) continue;   // drawn inside the incoming item's transition
      if (it.trans && it.trans.dur > 0 && T - it.start < it.trans.dur) {
        const a = E.transFrom(it);
        // progress by whole frames, as the export (frame k of n shows k / n), so stepped transitions match it exactly
        const fps = E.fps(), nf = Math.max(1, Math.round(Math.min(it.trans.dur, it.dur) * fps));
        const p = Math.max(0, Math.min(1, Math.floor((T - it.start) * fps + 1e-6) / nf));
        const LA = layer(0, W, H), LB = layer(1, W, H);
        let ra = null, rb = null;
        if (a && T < E.end(a)) { _lastRect = null; ready = drawItem(LA.getContext("2d"), a, T, W, H, variant) && ready; ra = _lastRect; }
        _lastRect = null; ready = drawItem(LB.getContext("2d"), it, T, W, H, variant) && ready; rb = _lastRect;
        // the transition runs inside the union of both pictures (the export's transition layer), not the whole canvas
        const R = unionRect(ra, rb);
        if (!R || (R.x < 1 && R.y < 1 && R.w > W - 2 && R.h > H - 2)) { transition(ctx, it.trans.type, LA, LB, p, W, H); continue; }
        const rx = Math.floor(R.x), ry = Math.floor(R.y), rw = Math.max(1, Math.ceil(R.x + R.w) - rx), rh = Math.max(1, Math.ceil(R.y + R.h) - ry);
        const SA = subLayer(0, rw, rh), SB = subLayer(1, rw, rh), SO = subLayer(2, rw, rh);
        SA.getContext("2d").drawImage(LA, rx, ry, rw, rh, 0, 0, rw, rh);
        SB.getContext("2d").drawImage(LB, rx, ry, rw, rh, 0, 0, rw, rh);
        transition(SO.getContext("2d"), it.trans.type, SA, SB, p, rw, rh);
        ctx.drawImage(SO, rx, ry);
        continue;
      }
      ready = drawItem(ctx, it, T, W, H, variant) && ready;
    }
    drawCaptions(ctx, T, W, H);
    ctx.restore();
    return ready;
  }
  pv.compose = compose;

  function drawCaptions(ctx, T, W, H) {
    for (const tr of E.tracks()) {
      if (tr.kind !== "captions" || tr.hidden) continue;
      for (const c of tr.items || []) {
        if (T < c.start || T >= c.start + c.dur || !c.text) continue;
        const { text, box } = E.captionAsText(tr.style, c.text);
        let hi = null;
        if (c.words && c.words.length && tr.style && tr.style.highlight) {
          const lt = T - c.start; hi = c.words.findIndex(w => lt >= w.t && lt < w.t + (w.d || 0.3));
          if (hi < 0) hi = null;
        }
        const unit = Math.min(W, H);
        const bmp = textBitmap(text, box.w * W, box.h * H, unit, hi, tr.style && tr.style.highlight);
        ctx.drawImage(bmp, box.x * W, box.y * H, box.w * W, box.h * H);
      }
    }
  }

  // ── video element sync ──
  const SYNC_EPS = 0.12;
  function syncVideos(T, playing) {
    const keep = new Set();
    for (const it of E.items()) {
      if (E.kind(it) !== "video") continue;
      const tr = E.track(it.track); if (!tr) continue;
      const lead = playing ? 1.5 : 0;
      const on = T >= it.start - lead && T < E.end(it);
      if (!on) continue;
      keep.add(it.id);
      const v = videoFor(it);
      if (!v.url) continue;
      const active = T >= it.start, held = E.isHold(it);   // a freeze frame stands still on its in-point
      const want = active ? E.srcTime(it, T) : (+it.in || 0);
      const rate = active && !held ? E.speedAt(it, T - it.start) : 1;
      if (v.next) stepNext(v, want, rate, playing && active && !held);
      const el = v.el;
      if (playing && active && !held) {
        if (Math.abs(el.playbackRate - rate) > 0.001 && rate >= 0.0625 && rate <= 16) { try { el.playbackRate = rate; } catch {} }
        const diff = el.currentTime - want;
        if (el.paused) { if (Math.abs(diff) > 0.05) el.currentTime = want; el.play().catch(() => {}); }
        else if (Math.abs(diff) > SYNC_EPS * Math.max(1, rate)) el.currentTime = want + 0.02 * rate;
      } else {
        if (!el.paused) el.pause();
        if (Math.abs(el.currentTime - want) > 0.5 / E.fps() && !v.seeking && el.readyState >= 1) { v.seeking = true; el.currentTime = want; }
      }
      routeAudio(v, it, T, active, playing);
    }
    for (const [id, v] of vids) {
      if (keep.has(id)) continue;
      if (!v.el.paused) v.el.pause();
      if (v.gain) v.gain.gain.value = 0;
      if (!E.item(id)) { dropNext(v); try { v.el.removeAttribute("src"); v.el.load(); } catch {} if (v.node) try { v.node.disconnect(); } catch {} vids.delete(id); }
    }
  }

  // ── audio ──
  let ac = null, master = null, outGain = null, meterL = null, meterR = null, kw = null;
  function audioCtx() {
    if (ac) return ac;
    ac = new (window.AudioContext || window.webkitAudioContext)({ latencyHint: "interactive", sampleRate: 48000 });
    // master = the mix bus (the meter reads it, so the preview volume does not change the loudness reading);
    // outGain = the preview volume to the speakers
    master = ac.createGain(); master.gain.value = 1;
    outGain = ac.createGain(); outGain.gain.value = pv.volume;
    master.connect(outGain); outGain.connect(ac.destination);
    // K-weighting (ITU BS.1770): high shelf +4 dB @ 1.68 kHz, high-pass @ 38 Hz; one analyser per channel
    const shelf = ac.createBiquadFilter(); shelf.type = "highshelf"; shelf.frequency.value = 1681; shelf.gain.value = 4;
    const hp = ac.createBiquadFilter(); hp.type = "highpass"; hp.frequency.value = 38; hp.Q.value = 0.5;
    master.connect(shelf); shelf.connect(hp);
    const split = ac.createChannelSplitter(2); hp.connect(split);
    meterL = ac.createAnalyser(); meterR = ac.createAnalyser(); meterL.fftSize = meterR.fftSize = 2048;
    split.connect(meterL, 0); split.connect(meterR, 1);
    kw = { buf: new Float32Array(2048), hist: [] };
    return ac;
  }
  pv.audioCtx = audioCtx;
  pv.volume = 1;
  pv.setVolume = (v) => { pv.volume = v; if (outGain) outGain.gain.value = v; };
  // momentary loudness (400 ms) and short-term (3 s) in LUFS
  pv.loudness = () => {
    if (!ac || !meterL) return null;
    const ms = (an) => { an.getFloatTimeDomainData(kw.buf); let s = 0; for (let i = 0; i < kw.buf.length; i++) s += kw.buf[i] * kw.buf[i]; return s / kw.buf.length; };
    const now = performance.now();
    kw.hist.push({ at: now, p: ms(meterL) + ms(meterR) });
    while (kw.hist.length && now - kw.hist[0].at > 3000) kw.hist.shift();
    const avg = (win) => { let s = 0, n = 0; for (const h of kw.hist) if (now - h.at <= win) { s += h.p; n++; } return n ? s / n : 0; };
    const L = (p) => p > 1e-10 ? -0.691 + 10 * Math.log10(p) : -70;
    return { m: L(avg(400)), s: L(avg(3000)) };
  };

  function routeAudio(v, it, T, active, playing) {
    if (!playing) { if (v.gain) v.gain.gain.value = 0; return; }
    const ctx = audioCtx();
    if (!v.node) {
      try { v.node = ctx.createMediaElementSource(v.el); v.gain = ctx.createGain(); v.node.connect(v.gain); v.gain.connect(master); }
      catch { v.node = null; }
    }
    const tr = E.track(it.track);
    const game = (it.audio && it.audio.game) || { on: true, vol: 1 };
    let g = active && !E.isHold(it) && E.trackAudible(tr) && game.on !== false ? (game.vol == null ? 1 : +game.vol) : 0;
    if (g > 0) g *= soundFade(it, T);
    if (v.gain) v.gain.gain.setTargetAtTime(g, ctx.currentTime, 0.012);
    else v.el.volume = Math.max(0, Math.min(1, g * pv.volume));
  }
  /** Sound level from fades + transitions at T (same rules as the engine: A fades out / B fades in over a transition). */
  function soundFade(it, T) {
    const lt = T - it.start; let a = E.fadeAlpha(it, lt);
    if (it.trans && it.trans.dur > 0 && lt < it.trans.dur) a *= Math.max(0, lt / it.trans.dur);
    for (const b of E.items()) {
      if (b === it || b.track !== it.track || !b.trans || !(b.trans.dur > 0)) continue;
      if (T >= b.start && T < b.start + b.trans.dur && E.transFrom(b) === it) a *= Math.max(0, 1 - (T - b.start) / b.trans.dur);
    }
    return a;
  }

  // decoded sound buffers (mic / chat sidecars, music) + their peak envelopes for waveforms and ducking
  const bufs = new Map();   // url -> {state, buf, peaks}
  E.waves = bufs;
  pv.buffer = (url) => {
    if (!url) return null;
    let b = bufs.get(url);
    if (!b) {
      b = { state: "loading", buf: null, peaks: null };
      bufs.set(url, b);
      fetch(url).then(r => r.ok ? r.arrayBuffer() : Promise.reject(r.status)).then(ab => audioCtx().decodeAudioData(ab)).then(buf => {
        b.buf = buf; b.peaks = peaksOf(buf); b.state = "ready"; E.onWave && E.onWave(url);
        if (pv.playing) restartAudio();
      }).catch(() => { b.state = "failed"; });
    }
    return b;
  };
  // 100 peak pairs per second (min/max of the mono mix) + RMS for ducking
  function peaksOf(buf) {
    const rate = 100, n = Math.max(1, Math.ceil(buf.duration * rate)), step = buf.sampleRate / rate;
    const mn = new Float32Array(n), mx = new Float32Array(n), rms = new Float32Array(n);
    const ch = [buf.getChannelData(0), buf.numberOfChannels > 1 ? buf.getChannelData(1) : null];
    for (let i = 0; i < n; i++) {
      let lo = 1, hi = -1, s2 = 0, cnt = 0;
      const a = Math.floor(i * step), b = Math.min(buf.length, Math.floor((i + 1) * step));
      for (let j = a; j < b; j += 2) { const v = ch[1] ? (ch[0][j] + ch[1][j]) * 0.5 : ch[0][j]; if (v < lo) lo = v; if (v > hi) hi = v; s2 += v * v; cnt++; }
      mn[i] = cnt ? lo : 0; mx[i] = cnt ? hi : 0; rms[i] = cnt ? Math.sqrt(s2 / cnt) : 0;
    }
    return { rate, mn, mx, rms, dur: buf.duration };
  }

  // the sounds of the project: [{it, kind: mic|chat|music, url, vol, on}]
  function soundSources() {
    const out = [];
    for (const it of E.items()) {
      const tr = E.track(it.track); if (!tr) continue;
      if (E.kind(it) === "video" && it.audio && !E.isHold(it)) {
        for (const k of ["mic", "chat"]) {
          const s = it.audio[k]; if (!s || !s.on || !s.path) continue;
          out.push({ it, kind: k, url: sideUrl(it, k), vol: s.vol == null ? 1 : +s.vol, track: tr });
        }
      } else if (E.kind(it) === "audio") out.push({ it, kind: "music", url: urlCache.get(it.src) || "", path: it.src, vol: it.vol == null ? 1 : +it.vol, track: tr });
    }
    return out;
  }
  function sideUrl(it, k) {
    const p = it.audio && it.audio[k] && it.audio[k].path;
    if (it.clip && window.SC) return SC.clipUrl(it.clip.replace(/\.mp4$/i, "") + "." + k + ".wav");
    return urlCache.get(p) || "";
  }
  pv.sideUrl = sideUrl;
  pv.soundSources = soundSources;

  let playing = [];   // [{node, gain, src}]
  function stopAudio() { for (const p of playing) { try { p.node.onended = null; p.node.stop(); } catch {} try { p.node.disconnect(); p.gain.disconnect(); } catch {} } playing = []; }
  function restartAudio() {
    stopAudio();
    if (!pv.playing) return;
    const ctx = audioCtx(), T = pv.now(), now = ctx.currentTime;
    for (const s of soundSources()) {
      if (!s.url) { if (s.path) mediaUrl(s.path).then(u => { if (u && pv.playing) restartAudio(); }); continue; }
      const b = pv.buffer(s.url); if (!b || !b.buf) continue;
      const it = s.it, end = E.end(it);
      if (end <= T) continue;
      const from = Math.max(T, it.start);
      const offset = E.srcTime(it, from);
      if (offset >= b.buf.duration) continue;
      const node = ctx.createBufferSource(); node.buffer = b.buf;
      node.playbackRate.value = s.kind === "music" ? 1 : E.speedAt(it, from - it.start);
      const gain = ctx.createGain(); gain.gain.value = 0;
      node.connect(gain); gain.connect(master);
      node.start(now + (from - T), offset, Math.max(0.01, (end - from) * (s.kind === "music" ? 1 : E.speedAt(it, 0))));
      playing.push({ node, gain, src: s, duck: 1 });
    }
  }
  pv.restartAudio = restartAudio;
  // per frame: volumes, fades, mute / solo, ducking
  function mixSounds(T) {
    if (!ac || !playing.length) return;
    const now = ac.currentTime, dt = 1 / 60;
    for (const p of playing) {
      const s = p.src, it = s.it, tr = E.track(it.track);
      if (!tr || T < it.start || T >= E.end(it)) { p.gain.gain.setTargetAtTime(0, now, 0.01); continue; }
      let g = E.trackAudible(tr) ? s.vol : 0;
      if (s.kind === "music") {
        g *= E.fadeAlpha(it, T - it.start);
        const d = it.duck;
        if (d && d.on) {
          const speech = speechAt(T, d.by || ["mic", "chat"], it);
          const target = speech ? Math.pow(10, (+d.db || -12) / 20) : 1;
          const tau = (speech ? (+d.attack || 80) : (+d.release || 400)) / 1000;
          p.duck += (target - p.duck) * (1 - Math.exp(-dt / Math.max(0.005, tau)));
          g *= p.duck;
        }
      } else {
        if (it.audio && it.audio[s.kind] && it.audio[s.kind].on === false) g = 0;
        g *= soundFade(it, T);
        if (it.ramp && it.ramp.length) { try { p.node.playbackRate.setTargetAtTime(E.speedAt(it, T - it.start), now, 0.02); } catch {} }
      }
      p.gain.gain.setTargetAtTime(g, now, 0.012);
    }
  }
  /** Is someone talking at T on the duck sources (mic / chat sidecars, or the game sound of clips)? */
  function speechAt(T, by, self) {
    for (const it of E.items()) {
      if (it === self || E.kind(it) !== "video" || T < it.start || T >= E.end(it)) continue;
      for (const k of by) {
        if (k === "game") { if ((it.audio && it.audio.game && it.audio.game.on !== false)) return true; continue; }
        const s = it.audio && it.audio[k]; if (!s || !s.on) continue;
        const b = bufs.get(sideUrl(it, k)); if (!b || !b.peaks) continue;
        const i = Math.floor(E.srcTime(it, T) * b.peaks.rate);
        let m = 0; for (let j = Math.max(0, i - 3); j <= Math.min(b.peaks.rms.length - 1, i + 3); j++) m = Math.max(m, b.peaks.rms[j]);
        if (m > 0.02) return true;
      }
    }
    return false;
  }
  pv.speechAt = speechAt;
  pv.preloadSounds = () => { for (const s of soundSources()) { if (s.url) pv.buffer(s.url); else if (s.path) mediaUrl(s.path).then(u => u && pv.buffer(u)); } };

  // ── clock / transport ──
  pv.now = () => pv.playing ? Math.max(0, pv.clock.t0 + (performance.now() - pv.clock.at) / 1000 * pv.clock.rate) : E.t;
  pv.play = () => {
    if (pv.playing) return;
    const dur = E.duration(); if (dur <= 0) return;
    if (E.t >= dur - 0.01) E.t = 0;
    audioCtx(); if (ac.state === "suspended") ac.resume();
    pv.playing = true; pv.clock = { t0: E.t, at: performance.now(), rate: 1 };
    restartAudio(); ensureLoop(); E.emitStatus && E.emitStatus();
  };
  pv.pause = () => {
    if (!pv.playing) return;
    E.t = pv.now(); pv.playing = false; stopAudio();
    for (const v of vids.values()) { if (!v.el.paused) v.el.pause(); if (v.gain) v.gain.gain.value = 0; }
    pv.dirty = true; ensureLoop(); E.emitStatus && E.emitStatus();
  };
  pv.toggle = () => pv.playing ? pv.pause() : pv.play();
  pv.seek = (t, keepPlaying) => {
    const dur = E.duration();
    t = Math.max(0, Math.min(dur > 0 ? dur : 0, t));
    E.t = t;
    if (pv.playing) { pv.clock = { t0: t, at: performance.now(), rate: 1 }; if (keepPlaying !== false) restartAudio(); }
    pv.dirty = true; ensureLoop();
  };
  pv.invalidate = () => { pv.dirty = true; ensureLoop(); };

  // ── render loop ──
  function ensureLoop() { if (!pv.raf) pv.raf = requestAnimationFrame(loop); }
  pv.ensureLoop = ensureLoop;
  let _lastSync = 0;
  function loop() {
    pv.raf = 0;
    if (!pv.canvas || !E.P) return;
    const visible = !pv.canvas.closest("[hidden]");
    let T = pv.now();
    if (pv.playing) {
      const dur = E.duration();
      if (T >= dur) { E.t = dur; pv.pause(); T = dur; }
      else E.t = T;
    }
    const now = performance.now();
    if (pv.playing || pv.dirty || now - _lastSync > 200) { syncVideos(T, pv.playing); _lastSync = now; }
    if (pv.playing) mixSounds(T);
    if (visible && (pv.playing || pv.dirty)) {
      const c = pv.canvas, W = c.width, H = c.height;
      const ready = compose(pv.ctx, T, W, H, E.variant);
      pv.dirty = !ready && !pv.playing ? pv.dirty : false;
      if (!ready && !pv.playing) setTimeout(() => { pv.dirty = true; ensureLoop(); }, 60);
    }
    if (pv.onFrame) pv.onFrame(T);
    if (pv.playing || pv.dirty) ensureLoop();
  }

  pv.attach = (canvas) => { pv.canvas = canvas; pv.ctx = canvas.getContext("2d", { alpha: false }); pv.dirty = true; ensureLoop(); };
  pv.resize = (cssW, cssH) => {
    if (!pv.canvas) return;
    const dpr = Math.min(2, window.devicePixelRatio || 1) * pv.quality;
    const { w, h } = E.canvasSize();
    const W = Math.max(2, Math.min(w, Math.round(cssW * dpr))), H = Math.max(2, Math.round(W * h / w));
    if (pv.canvas.width !== W || pv.canvas.height !== H) { pv.canvas.width = W; pv.canvas.height = H; }
    pv.dirty = true; ensureLoop();
  };
  pv.release = () => {
    pv.pause();
    for (const v of vids.values()) { dropNext(v); try { v.el.removeAttribute("src"); v.el.load(); } catch {} if (v.node) try { v.node.disconnect(); } catch {} }
    vids.clear();
  };

  // A still at T for the control API's snapshot (source "preview"): seeks every picture, waits for the frames.
  pv.snapshot = async (t, width, variant) => {
    const wasPlaying = pv.playing; if (wasPlaying) pv.pause();
    const v0 = E.variant; E.variant = variant || "main";
    try {
      E.t = Math.max(0, t || 0);
      const { w, h } = E.canvasSize(variant);
      const W = Math.min(w, Math.max(64, width || 1280)), H = Math.round(W * h / w);
      const c = document.createElement("canvas"); c.width = W; c.height = H;
      const end = performance.now() + 8000; let ok = false;
      while (performance.now() < end) {
        syncVideos(E.t, false);
        ok = compose(c.getContext("2d"), E.t, W, H, variant);
        const seeking = [...vids.values()].some(v => v.seeking);
        if (ok && !seeking) break;
        await new Promise(r => setTimeout(r, 50));
      }
      return { png: c.toDataURL("image/png").split(",")[1], ready: ok };
    } finally { E.variant = v0; pv.dirty = true; ensureLoop(); }
  };

  // ── text PNGs for the export engine (same renderer as the preview, at the output canvas size) ──
  let _txT = 0;
  pv.scheduleTextUpload = () => { clearTimeout(_txT); _txT = setTimeout(uploadTexts, 450); };
  async function uploadTexts() {
    if (!E.native || !E.P) return;
    const variants = ["main"].concat(E.hasPhone() ? ["phone"] : []);
    const jobs = [];
    for (const variant of variants) {
      const { w: W, h: H } = E.canvasSize(variant), unit = Math.min(W, H);
      for (const it of E.items()) {
        const kind = E.kind(it);
        if (kind !== "text" && kind !== "shape") continue;
        const ov = it.variants && it.variants[variant];
        if (ov && ov.hidden) continue;
        const box = (ov && ov.box) || it.box || { x: 0.1, y: 0.72, w: 0.8, h: 0.16 };   // as C# Build: the base box
        const bw = Math.max(2, rEven(box.w * W)), bh = Math.max(2, rEven(box.h * H));
        for (const s of itemStates(it, E.fps())) jobs.push({ kind, text: s, bw, bh, unit });
      }
      // (caption tracks are burned in by the render engine itself)
    }
    for (const j of jobs) {
      const key = JSON.stringify({ text: j.text, bw: j.bw, bh: j.bh, unit: j.unit });
      const seen = (E.P && E.P.id || "") + "|" + key;    // the PNGs live in each project's assets folder
      if (_uploaded.has(seen)) continue;
      const k = await E.call("EditorTextKey", key);
      if (k && k.have) { _uploaded.add(seen); continue; }
      const c = document.createElement("canvas"); c.width = j.bw; c.height = j.bh;
      if (j.kind === "shape") E.drawShape(c.getContext("2d"), j.text, 0, 0, j.bw, j.bh, j.unit);
      else E.drawTextBox(c.getContext("2d"), j.text, 0, 0, j.bw, j.bh, j.unit);
      const path = await E.call("EditorTextPng", key, c.toDataURL("image/png"));
      if (path) _uploaded.add(seen);
    }
  }
  // The pictures a text / shape item goes through (mirror of EditorEngineProject.TextStates / ShapeStates / Sample).
  const MAX_STATES = 1200;
  function itemStates(it, fps) {
    if (E.kind(it) === "shape") {
      const s = it.shape || { kind: "rect" };
      const key = (p) => { const o = Object.assign({}, s); delete o.draw; o.__shape = 1; o.p = Math.round(p * 1e5) / 1e5; return o; };
      if (!(s.draw && s.draw.on === true)) return [key(1)];
      return sample(+it.dur || 0, fps, lt => key(E.fx.quantProgress(E.fx.drawProgress(s, lt))));
    }
    const t = it.text || {};
    const counter = !!(t.counter && typeof t.counter === "object" && t.counter.on !== false);
    if (!counter && !E.fx.hasTypewriter(it.anim)) return [E.fx.textAt(it, 0)];
    return sample(+it.dur || 0, fps, lt => E.fx.textAt(it, lt));
  }
  function sample(dur, fps, at) {
    let r = [], last = "";
    const n = Math.max(1, Math.ceil(dur * fps - 1e-6));
    for (let k = 0; k < n; k++) {
      const s = at(k / fps), sig = JSON.stringify(s);
      if (sig === last) continue;
      last = sig; r.push(s);
    }
    while (r.length > MAX_STATES) r = r.filter((_, i) => i % 2 === 0 || i === r.length - 1);
    return r;
  }
  pv.itemStates = itemStates;
  const _uploaded = new Set();
  // .NET Math.Round (half to even), so the pixel sizes in the cache key match C#
  function rEven(x) { const f = Math.floor(x), d = x - f; if (Math.abs(d - 0.5) < 1e-9) return f % 2 === 0 ? f : f + 1; return Math.round(x); }
  pv.uploadTexts = uploadTexts;
})();
