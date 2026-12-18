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
  function imageItemSrc(it) {
    const u = urlCache.get(it.src);
    if (u === undefined) { mediaUrl(it.src).then(() => { pv.dirty = true; ensureLoop(); }); return null; }
    return imgFor(u);
  }

  // ── text ──
  /** Draws a text item into ctx inside the box (x, y, w, h) — the ONE text renderer (preview + export PNGs).
   *  unit = the canvas short side in the same pixels; hi = index of a word to highlight (captions). */
  E.drawTextBox = function (ctx, t, x, y, w, h, unit, hi, hiColor) {
    t = t || {};
    const size = Math.max(2, (+t.size || 0.075) * unit);
    const font = (t.italic ? "italic " : "") + (t.bold ? "700 " : "400 ") + size.toFixed(2) + "px " + JSON.stringify(t.font || "Segoe UI") + ", 'Segoe UI', sans-serif";
    ctx.save();
    ctx.font = font; ctx.textBaseline = "middle";
    const lineH = size * (+t.lineHeight || 1.15);
    const bg = t.bg || {}, bgOn = !!bg.on;
    const pad = bgOn ? (+bg.pad || 0.3) * size : 0;
    const maxW = Math.max(10, w - pad * 2);
    const lines = []; let wi = 0;
    for (const para of String(t.value == null ? "" : t.value).replace(/\r/g, "").split("\n")) {
      let cur = [], curS = "";
      for (const word of para.split(" ")) {
        const tryS = cur.length ? curS + " " + word : word;
        if (cur.length && ctx.measureText(tryS).width > maxW) { lines.push({ s: curS, words: cur }); cur = [{ w: word, i: wi }]; curS = word; }
        else { cur.push({ w: word, i: wi }); curS = tryS; }
        wi++;
      }
      lines.push({ s: curS, words: cur });
    }
    const totalH = lines.length * lineH;
    const align = t.align || "center", valign = t.valign || "middle";
    const top = valign === "top" ? y + pad : valign === "bottom" ? y + h - pad - totalH : y + (h - totalH) / 2;
    const widths = lines.map(l => ctx.measureText(l.s).width);
    const maxLine = widths.length ? Math.max(...widths) : 0;
    const X = (lw) => align === "left" ? x + pad : align === "right" ? x + w - pad - lw : x + (w - lw) / 2;
    if (bgOn && maxLine > 0) {
      ctx.fillStyle = rgba(bg.color || "#000000", bg.opacity == null ? 0.55 : +bg.opacity);
      const r = Math.min((+bg.radius || 0.25) * size, (totalH + pad * 1.2) / 2);
      roundRect(ctx, X(maxLine) - pad, top - pad * 0.6, maxLine + pad * 2, totalH + pad * 1.2, r); ctx.fill();
    }
    const ol = t.outline || {}, sh = t.shadow || {};
    const drawLines = (mode) => {
      lines.forEach((l, i) => {
        if (!l.s) return;
        const ly = top + i * lineH + lineH / 2;
        if (hi == null || mode === "stroke") { mode === "stroke" ? ctx.strokeText(l.s, X(widths[i]), ly) : ctx.fillText(l.s, X(widths[i]), ly); return; }
        let cx = X(widths[i]);
        l.words.forEach((wd, k) => {
          const s = (k ? " " : "") + wd.w;
          ctx.fillStyle = wd.i === hi ? (hiColor || "#ffd23f") : (t.color || "#ffffff");
          ctx.fillText(s, cx, ly); cx += ctx.measureText(s).width;
        });
      });
    };
    ctx.textAlign = "left";
    if (sh.on) {
      ctx.save();
      ctx.shadowColor = rgba(sh.color || "#000000", sh.opacity == null ? 0.6 : +sh.opacity);
      ctx.shadowBlur = (+sh.blur || 0.25) * size; ctx.shadowOffsetX = (+sh.x || 0.03) * size; ctx.shadowOffsetY = (+sh.y || 0.05) * size;
      ctx.fillStyle = rgba(sh.color || "#000000", sh.opacity == null ? 0.6 : +sh.opacity);
      drawLines("fill");
      ctx.restore();
    }
    if (ol.on) { ctx.lineJoin = "round"; ctx.miterLimit = 2; ctx.strokeStyle = ol.color || "#000000"; ctx.lineWidth = (+ol.width || 0.1) * size * 2; drawLines("stroke"); }
    ctx.fillStyle = t.color || "#ffffff";
    drawLines("fill");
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
      const tr = E.track(it.track); if (!tr || tr.hidden) continue;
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
    let a = g.opacity * E.fadeAlpha(it, lt) * (alphaMul == null ? 1 : alphaMul);
    if (a <= 0.002) return true;
    let src = null, sw = 0, sh = 0;
    const k = E.kind(it);
    if (k === "video") {
      const v = videoFor(it);
      if (v.el.readyState >= 2) { src = v.el; sw = v.el.videoWidth; sh = v.el.videoHeight; }
      else return false;
    } else if (k === "image") {
      const im = imageItemSrc(it); if (!im) return false;
      src = im; sw = im.naturalWidth; sh = im.naturalHeight;
    } else if (k === "text") {
      const bw = g.box.w * W, bh = g.box.h * H;
      if (bw < 2 || bh < 2) return true;
      const unit = Math.min(W, H);
      src = textBitmap(it.text, bw, bh, unit); sw = src.width; sh = src.height;
      ctx.save(); ctx.globalAlpha = Math.min(1, a);
      ctx.drawImage(src, 0, 0, sw, sh, g.box.x * W, g.box.y * H, bw, bh);
      ctx.restore();
      return true;
    }
    if (!src || sw < 2 || sh < 2) return false;
    if (g.auto === "blur") {
      const pb = placement(sw, sh, g.crop, { x: 0, y: 0, w: 1, h: 1 }, "cover", W, H);
      if (pb) {
        ctx.save(); ctx.globalAlpha = Math.min(1, a * 0.55); ctx.filter = "blur(" + Math.round(Math.min(W, H) * 0.03) + "px)";
        ctx.drawImage(src, pb.sx, pb.sy, pb.sw, pb.sh, pb.dx, pb.dy, pb.dw, pb.dh); ctx.restore();
      }
    }
    const p = placement(sw, sh, g.crop, g.box, g.fit, W, H);
    if (!p) return true;
    ctx.save(); ctx.globalAlpha = Math.min(1, a);
    if (it.blur > 0) ctx.filter = "blur(" + (it.blur / 1080 * H).toFixed(1) + "px)";
    ctx.drawImage(src, p.sx, p.sy, p.sw, p.sh, p.dx, p.dy, p.dw, p.dh);
    ctx.restore();
    return true;
  }
  pv.drawItem = drawItem;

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
      default: draw(A, 1 - p); draw(B, p); return;   // fade, dissolve
    }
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
      if (asA.has(it.id)) continue;   // drawn inside the incoming item's transition
      if (it.trans && it.trans.dur > 0 && T - it.start < it.trans.dur) {
        const a = E.transFrom(it);
        const p = Math.max(0, Math.min(1, (T - it.start) / Math.min(it.trans.dur, it.dur)));
        const LA = layer(0, W, H), LB = layer(1, W, H);
        if (a && T < E.end(a)) ready = drawItem(LA.getContext("2d"), a, T, W, H, variant) && ready;
        ready = drawItem(LB.getContext("2d"), it, T, W, H, variant) && ready;
        transition(ctx, it.trans.type, LA, LB, p, W, H);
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
      const active = T >= it.start;
      const want = active ? E.srcTime(it, T) : (+it.in || 0);
      const rate = active ? E.speedAt(it, T - it.start) : 1;
      if (v.next) stepNext(v, want, rate, playing && active);
      const el = v.el;
      if (playing && active) {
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
    let g = active && E.trackAudible(tr) && game.on !== false ? (game.vol == null ? 1 : +game.vol) : 0;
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
      if (E.kind(it) === "video" && it.audio) {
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
        if (E.kind(it) !== "text") continue;
        const ov = it.variants && it.variants[variant];
        if (ov && ov.hidden) continue;
        const box = (ov && ov.box) || it.box || { x: 0.1, y: 0.72, w: 0.8, h: 0.16 };   // as C# Build: the base box
        jobs.push({ text: it.text || {}, bw: Math.max(2, rEven(box.w * W)), bh: Math.max(2, rEven(box.h * H)), unit });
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
      E.drawTextBox(c.getContext("2d"), j.text, 0, 0, j.bw, j.bh, j.unit);
      const path = await E.call("EditorTextPng", key, c.toDataURL("image/png"));
      if (path) _uploaded.add(seen);
    }
  }
  const _uploaded = new Set();
  // .NET Math.Round (half to even), so the pixel sizes in the cache key match C#
  function rEven(x) { const f = Math.floor(x), d = x - f; if (Math.abs(d - 0.5) < 1e-9) return f % 2 === 0 ? f : f + 1; return Math.round(x); }
  pv.uploadTexts = uploadTexts;
})();
