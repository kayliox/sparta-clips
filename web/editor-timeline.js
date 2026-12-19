// Sparta Clips editor — timeline: one DPR canvas (ruler, markers, tracks, items, playhead) + DOM track headers.
// Drag / trim / fades / keyframes / markers are previewed locally at 60+ fps and committed as ONE op batch on release
// (one undo step). Magnetic snapping with a visible guide line (Alt = off, N toggles), Ctrl+wheel zoom anchored at the
// mouse (animated), wheel = time scroll, Shift+wheel = track scroll, marquee multi-select, razor tool.
(function () {
  "use strict";
  const E = window.SCEd;
  const RULER = 30, ROW_V = 62, ROW_A = 46, ROW_C = 34, KF_STRIP = 9, EDGE = 7;
  const tl = E.tl = {
    pps: 40, target: 40, anchorT: 0, anchorX: 0, x0: 0, y0: 0, tool: "select", snap: true,
    hover: null, drag: null, snapLine: null, flash: new Map(), dirty: true,
    canvas: null, ctx: null, heads: null, W: 0, H: 0, dpr: 1, follow: true,
  };
  const rowH = (t) => t.kind === "audio" ? ROW_A : t.kind === "captions" ? ROW_C : ROW_V;
  tl.rowH = rowH;
  // y layout of the rows (content coords, below the ruler)
  function layout() {
    let y = 0; const out = [];
    for (const t of E.rows()) { const h = rowH(t); out.push({ t, y, h }); y += h + 2; }
    return { rows: out, total: y };
  }
  tl.layout = layout;
  const tToX = (t) => (t - tl.x0) * tl.pps;
  const xToT = (x) => tl.x0 + x / tl.pps;
  tl.tToX = tToX; tl.xToT = xToT;

  // ── setup ──
  tl.mount = (host) => {
    host.innerHTML = `<div class="ed-tl-heads"><div class="ed-tl-corner"><div class="ed-tl-tools">`
      + `<button class="ed-ico-btn on" data-tool="select" title="Select / move (V)">${ICO.cursor}</button>`
      + `<button class="ed-ico-btn" data-tool="razor" title="Razor: click to split (C)">${ICO.razor}</button>`
      + `<button class="ed-ico-btn on" data-snap title="Magnetic snapping (N). Hold Alt to drag freely">${ICO.magnet}</button>`
      + `</div><div class="ed-tl-zoom"><button class="ed-ico-btn" data-fit title="Fit the whole project (Shift+Z)">${ICO.fit}</button>`
      + `<input type="range" class="ed-zoom" min="0" max="1000" step="1" title="Zoom (Ctrl+wheel, Ctrl + / -)"></div></div>`
      + `<div class="ed-tl-headlist"><div class="ed-tl-headinner"></div></div>`
      + `<div class="ed-tl-addtracks"><button class="ed-mini" data-add="video" title="Add a video track">+ Video</button><button class="ed-mini" data-add="audio" title="Add an audio track">+ Audio</button><button class="ed-mini" data-add="captions" title="Add a captions track">+ Captions</button><button class="ed-mini" data-add-photo title="Add a photo, GIF or sticker at the playhead (Ctrl+V pastes one)">+ Photo</button></div></div>`
      + `<div class="ed-tl-main"><canvas class="ed-tl-canvas" tabindex="-1"></canvas><div class="ed-tl-tip" hidden></div></div>`;
    tl.host = host;
    tl.canvas = host.querySelector(".ed-tl-canvas"); tl.ctx = tl.canvas.getContext("2d");
    tl.heads = host.querySelector(".ed-tl-headinner");
    tl.tip = host.querySelector(".ed-tl-tip");
    tl.zoomEl = host.querySelector(".ed-zoom");
    host.querySelectorAll("[data-tool]").forEach(b => b.addEventListener("click", () => tl.setTool(b.dataset.tool)));
    host.querySelector("[data-snap]").addEventListener("click", () => tl.setSnap(!tl.snap));
    host.querySelector("[data-fit]").addEventListener("click", () => tl.fit(true));
    host.querySelectorAll("[data-add]").forEach(b => b.addEventListener("click", () => E.apply({ op: "add_track", track: { kind: b.dataset.add } })));
    host.querySelector("[data-add-photo]").addEventListener("click", () => E.pickPhoto && E.pickPhoto());
    tl.zoomEl.addEventListener("input", () => { const t = E.pv.playing ? E.pv.now() : E.t; tl.zoomTo(sliderToPps(+tl.zoomEl.value), tToX(t), false); });
    const main = host.querySelector(".ed-tl-main");
    new ResizeObserver(() => resize(main)).observe(main);
    const cv = tl.canvas;
    cv.addEventListener("pointerdown", onDown);
    cv.addEventListener("pointermove", onMove);
    cv.addEventListener("pointerup", onUp);
    cv.addEventListener("pointercancel", onUp);
    cv.addEventListener("pointerleave", () => { if (!tl.drag) { tl.hover = null; hideTip(); tl.invalidate(); } });
    cv.addEventListener("dblclick", onDbl);
    cv.addEventListener("contextmenu", onContext);
    cv.addEventListener("wheel", onWheel, { passive: false });
    host.querySelector(".ed-tl-headlist").addEventListener("wheel", (e) => { e.preventDefault(); scrollY(e.deltaY); }, { passive: false });
    // drops from the bin
    main.addEventListener("dragenter", onDragOver);
    main.addEventListener("dragover", onDragOver);
    main.addEventListener("dragleave", () => { tl.dropGhost = null; tl.invalidate(); });
    main.addEventListener("drop", onDrop);
    E.on(() => { renderHeads(); tl.invalidate(); });
    E.pv.onFrame = (T) => { tl.followPlayhead(T); tl.invalidate(); E.onTime && E.onTime(T); };
    loop();
  };
  function resize(main) {
    const r = main.getBoundingClientRect(), dpr = window.devicePixelRatio || 1;
    tl.W = Math.max(10, r.width); tl.H = Math.max(10, r.height); tl.dpr = dpr;
    tl.canvas.width = Math.round(tl.W * dpr); tl.canvas.height = Math.round(tl.H * dpr);
    tl.canvas.style.width = tl.W + "px"; tl.canvas.style.height = tl.H + "px";
    clampScroll(); tl.invalidate();
  }
  tl.setTool = (t) => { tl.tool = t; tl.host.querySelectorAll("[data-tool]").forEach(b => b.classList.toggle("on", b.dataset.tool === t)); tl.canvas.style.cursor = t === "razor" ? "crosshair" : ""; E.paintTools && E.paintTools(); };
  tl.setSnap = (on) => { tl.snap = on; tl.host.querySelector("[data-snap]").classList.toggle("on", on); E.toast && E.toast(on ? "Snapping on" : "Snapping off"); E.paintTools && E.paintTools(); };

  // ── zoom / scroll ──
  const MIN_PPS = 0.5, MAX_PPS = 2400;
  const ppsToSlider = (p) => Math.round(Math.log(p / MIN_PPS) / Math.log(MAX_PPS / MIN_PPS) * 1000);
  const sliderToPps = (v) => MIN_PPS * Math.pow(MAX_PPS / MIN_PPS, v / 1000);
  /** Zoom to pps keeping the time under screen x fixed; animated unless instant. */
  tl.zoomTo = (pps, x, animate) => {
    pps = Math.max(MIN_PPS, Math.min(MAX_PPS, pps));
    tl.anchorX = x; tl.anchorT = xToT(x); tl.target = pps;
    if (!animate) { tl.pps = pps; tl.x0 = tl.anchorT - x / pps; clampScroll(); }
    tl.invalidate();
  };
  tl.zoomBy = (f, x) => tl.zoomTo(tl.target * f, x == null ? tToX(E.pv.now()) : x, true);
  tl.fit = (animate) => {
    const d = Math.max(5, E.duration());
    const pps = Math.max(MIN_PPS, Math.min(MAX_PPS, (tl.W - 40) / d));
    if (animate) { tl.anchorX = 0; tl.anchorT = 0; tl.target = pps; tl.fitting = true; tl.invalidate(); }
    else { tl.pps = tl.target = pps; tl.x0 = 0; clampScroll(); tl.invalidate(); }
  };
  function clampScroll() {
    const d = E.duration();
    const maxX0 = Math.max(0, d + 10 - (tl.W * 0.6) / tl.pps);
    tl.x0 = Math.max(0, Math.min(maxX0, tl.x0));
    const lay = layout();
    tl.y0 = Math.max(0, Math.min(Math.max(0, lay.total - (tl.H - RULER) + 20), tl.y0));
  }
  function scrollY(dy) { tl.y0 += dy; clampScroll(); syncHeads(); tl.invalidate(); }
  tl.followPlayhead = (T) => {
    if (!E.pv.playing || tl.drag) return;
    const x = tToX(T);
    if (x > tl.W - 40 || x < 0) { tl.x0 = T - 40 / tl.pps; clampScroll(); }
  };
  tl.reveal = (t) => { const x = tToX(t); if (x < 20 || x > tl.W - 20) { tl.x0 = t - tl.W * 0.3 / tl.pps; clampScroll(); tl.invalidate(); } };

  function onWheel(e) {
    e.preventDefault();
    const r = tl.canvas.getBoundingClientRect(), x = e.clientX - r.left;
    tl.glide = null;
    if (e.ctrlKey || e.metaKey) { tl.zoomBy(Math.exp(-e.deltaY * 0.0018), x); return; }
    if (e.shiftKey) { scrollY(e.deltaY); return; }
    const d = Math.abs(e.deltaX) > Math.abs(e.deltaY) ? e.deltaX : e.deltaY;
    tl.x0 += d / tl.pps; clampScroll(); tl.fitting = false; tl.target = tl.pps; tl.invalidate();
  }

  // ── hit testing ──
  function rowAt(y) {
    if (y < RULER) return null;
    const cy = y - RULER + tl.y0;
    for (const r of layout().rows) if (cy >= r.y && cy < r.y + r.h) return r;
    return null;
  }
  function itemsOf(t) { return t.kind === "captions" ? (t.items || []) : E.items().filter(i => i.track === t.id); }
  /** What is under (x, y): {kind: ruler|marker|item|trim|fade|kf|trans|empty, ...}. */
  function hit(x, y) {
    if (y < RULER) {
      for (const m of (E.P && E.P.markers) || []) if (Math.abs(tToX(m.t) - x) <= 6 && y < 16) return { kind: "marker", m };
      return { kind: "ruler" };
    }
    const r = rowAt(y); if (!r) return { kind: "empty" };
    const top = RULER + r.y - tl.y0;
    const its = itemsOf(r.t);
    // topmost = last drawn (selected drawn last)
    for (let i = its.length - 1; i >= 0; i--) {
      const it = its[i], x1 = tToX(it.start), x2 = tToX(E.end(it));
      if (x < x1 - 3 || x > x2 + 3) continue;
      const w = x2 - x1, edge = Math.min(EDGE, w / 4);
      const lt = xToT(x) - it.start;
      // keyframe diamonds (bottom strip)
      if (it.kf && y > top + r.h - KF_STRIP - 2) {
        for (const prop of ["box", "crop", "opacity"]) for (const k of (it.kf[prop] || [])) if (Math.abs(tToX(it.start + k.t) - x) <= 5) return { kind: "kf", it, r, prop, k };
      }
      // fade handles (top corners)
      if (y < top + 12 && r.t.kind !== "captions") {
        const fi = x1 + (it.fadeIn || 0) * tl.pps, fo = x2 - (it.fadeOut || 0) * tl.pps;
        if (Math.abs(x - fi) <= 6 && w > 30) return { kind: "fade", it, r, side: "in" };
        if (Math.abs(x - fo) <= 6 && w > 30) return { kind: "fade", it, r, side: "out" };
      }
      if (it.trans && it.trans.dur > 0 && x >= x1 && x <= x1 + it.trans.dur * tl.pps && y > top + r.h / 2 - 10 && y < top + r.h / 2 + 10 && w > 24) return { kind: "trans", it, r };
      if (x <= x1 + edge) return { kind: "trim", it, r, edge: "start" };
      if (x >= x2 - edge) return { kind: "trim", it, r, edge: "end" };
      if (x >= x1 && x <= x2) return { kind: "item", it, r, lt };
    }
    // the playhead line over empty space can be grabbed too (over an item, the item wins)
    if (Math.abs(x - tToX(E.pv.now())) <= 4) return { kind: "playhead", r };
    return { kind: "empty", r };
  }

  // ── snapping ──
  function snapPoints(exclude) {
    const pts = [0, E.pv.now()];
    for (const it of E.items()) { if (exclude.has(it.id)) continue; pts.push(it.start, E.end(it)); }
    for (const t of E.tracks()) if (t.kind === "captions") for (const c of t.items || []) if (!exclude.has(c.id)) pts.push(c.start, c.start + c.dur);
    for (const m of (E.P && E.P.markers) || []) pts.push(m.t);
    return pts;
  }
  /** Snap candidate times; returns {t, delta} for the best (in pixels), or null. */
  function snapTo(times, pts, alt) {
    if (!tl.snap || alt) return null;
    const thr = 9 / tl.pps;
    let best = null;
    for (const a of times) for (const p of pts) { const d = p - a; if (Math.abs(d) <= thr && (!best || Math.abs(d) < Math.abs(best.delta))) best = { t: p, delta: d }; }
    return best;
  }

  // ── pointer ──
  function local(e) { const r = tl.canvas.getBoundingClientRect(); return { x: e.clientX - r.left, y: e.clientY - r.top }; }
  function locked(it) { const t = E.track(it.__cap || it.track); return !!(t && t.locked); }
  // ── pan (left-drag on empty track space, Space+drag anywhere, middle-drag): a flick keeps gliding with friction ──
  function startPan(e, click) {
    tl.glide = null;
    tl.drag = { kind: "pan", sx: e.clientX, sy: e.clientY, x0: tl.x0, y0: tl.y0, click, moved: false, samples: [{ t: performance.now(), x: e.clientX }] };
    tl.canvas.setPointerCapture(e.pointerId);
    tl.canvas.style.cursor = "grabbing";
  }
  function panMove(d, e) {
    if (Math.abs(e.clientX - d.sx) + Math.abs(e.clientY - d.sy) > 3) d.moved = true;
    tl.x0 = d.x0 - (e.clientX - d.sx) / tl.pps; tl.y0 = d.y0 - (e.clientY - d.sy); tl.fitting = false; tl.target = tl.pps;
    clampScroll(); syncHeads(); tl.invalidate();
    const now = performance.now(); d.samples.push({ t: now, x: e.clientX });
    while (d.samples.length > 2 && now - d.samples[0].t > 90) d.samples.shift();
  }
  function panEnd(d) {
    const s = d.samples, now = performance.now();
    if (!d.moved || s.length < 2 || now - s[s.length - 1].t > 60) return;
    const v = (s[s.length - 1].x - s[0].x) / Math.max(8, s[s.length - 1].t - s[0].t);   // screen px per ms
    if (Math.abs(v) > 0.35) tl.glide = { v: Math.max(-4, Math.min(4, v)), last: now };
  }
  function glideTick(now) {
    const g = tl.glide, dt = Math.min(40, now - g.last); g.last = now;
    const before = tl.x0;
    tl.x0 -= g.v * dt / tl.pps; clampScroll(); tl.invalidate();
    g.v *= Math.pow(0.993, dt);   // friction: the speed halves about every 100 ms
    if (Math.abs(g.v) < 0.03 || tl.x0 === before) tl.glide = null;
  }
  tl.stopGlide = () => { tl.glide = null; };

  // ── scrubbing (ruler / playhead): hold still to zoom in for frame-accurate placement, go lower for finer moves ──
  const HOLD_MS = 350, FRAME_PX = 18, FINE_FROM = RULER + 10;
  function startScrub(e, x, y) {
    tl.glide = null;
    const t = Math.max(0, xToT(x));
    tl.drag = { kind: "scrub", t, px: x, mx: x, my: y, hx: x, hy: y, still: performance.now(), zoomed: false, prevPps: tl.target, edge: 0, fineFrom: Math.max(FINE_FROM, y + 10) };
    tl.canvas.setPointerCapture(e.pointerId);
    E.pv.seek(E.snapFrame(t)); scrubTip(tl.drag);
  }
  /** 1 = the playhead follows the mouse; lower = finer (the mouse moves further than the playhead). */
  const fineOf = (y, from) => y <= from ? 1 : Math.max(0.04, 1 / (1 + (y - from) / 45));
  function scrubMove(d, x, y, e) {
    d.mx = x; d.my = y;
    if (Math.abs(x - d.hx) + Math.abs(y - d.hy) > 3) { d.hx = x; d.hy = y; d.still = performance.now(); }
    const f = fineOf(y, d.fineFrom);
    let t;
    if (f >= 1) {
      t = Math.max(0, xToT(Math.max(0, Math.min(tl.W, x))));
      const s = snapTo([t], snapPoints(new Set()).slice(2), e.altKey); tl.snapLine = s ? s.t : null; if (s) t = s.t;
    } else { t = Math.max(0, d.t + (x - d.px) / tl.pps * f); tl.snapLine = null; }
    d.px = x; d.t = Math.min(t, Math.max(E.duration(), 0) + 10);
    d.fine = f;
    // past either edge: the view scrolls on its own (scrubTick), faster the further out
    const m = 24; d.edge = f >= 1 ? (x < m ? x - m : x > tl.W - m ? x - (tl.W - m) : 0) : 0;
    E.pv.seek(E.snapFrame(d.t)); scrubTip(d);
  }
  function scrubTick(d, now, dt) {
    // hold still: smooth zoom in around the playhead (eased by the zoom animation in loop())
    const want = Math.min(MAX_PPS, E.fps() * FRAME_PX);
    if (!d.zoomed && now - d.still > HOLD_MS && tl.target < want * 0.8) {
      d.zoomed = true; d.prevPps = tl.target; tl.fitting = false;
      tl.zoomTo(want, tToX(d.t), true);
    }
    if (d.edge) {
      tl.x0 += Math.sign(d.edge) * Math.min(40, Math.abs(d.edge)) * 0.3 * (dt / 16.7) / tl.pps; clampScroll();
      d.t = Math.max(0, xToT(Math.max(0, Math.min(tl.W, d.mx)))); d.px = d.mx;
      tl.anchorT = d.t; tl.anchorX = tToX(d.t);
      E.pv.seek(E.snapFrame(d.t)); tl.invalidate();
    }
    scrubTip(d);
  }
  function scrubTip(d) {
    const T = E.snapFrame(d.t), fr = Math.round(T * E.fps());
    const x = Math.max(0, Math.min(tl.W, tToX(T)));
    showTip(x - 12, RULER + 34, E.fmt(T, true) + "  ·  frame " + fr + (d.fine && d.fine < 1 ? "  ·  fine ×" + (1 / d.fine).toFixed(1) : ""));
  }
  tl.scrubbing = () => !!(tl.drag && tl.drag.kind === "scrub");

  function onDown(e) {
    if (e.button === 1 || (e.button === 0 && E.spaceHeld)) {
      e.preventDefault(); if (e.button === 0 && E.onSpacePan) E.onSpacePan();
      startPan(e, false); return;
    }
    if (e.button !== 0) return;
    tl.canvas.focus({ preventScroll: true });
    const { x, y } = local(e); let h = hit(x, y);
    if (h.kind === "playhead" && (e.shiftKey || e.ctrlKey || e.metaKey)) h = { kind: "empty", r: h.r };   // Shift / Ctrl+drag always draws a box
    tl.canvas.setPointerCapture(e.pointerId);
    if (h.kind === "ruler" || h.kind === "playhead") { startScrub(e, x, y); return; }
    if (h.kind === "marker") {
      E.selMarker = h.m.id; E.sel.clear(); E.emitSel();
      tl.drag = { kind: "marker", m: h.m, sx: x, orig: h.m.t, moved: false }; return;
    }
    if (tl.tool === "razor" && (h.kind === "item" || h.kind === "trim")) {
      let t = xToT(x); const s = snapTo([t], snapPoints(new Set()), e.altKey); if (s) t = s.t;
      if (!locked(h.it)) E.apply({ op: "split_item", id: h.it.id, t: E.snapFrame(t) }, "Split");
      return;
    }
    if (h.kind === "item" || h.kind === "trim" || h.kind === "fade" || h.kind === "kf" || h.kind === "trans") {
      const it = h.it;
      if (e.ctrlKey || e.metaKey) { if (E.sel.has(it.id)) E.sel.delete(it.id); else E.sel.add(it.id); E.emitSel(); return; }
      if (e.shiftKey && E.sel.size) {   // range select on the same row
        const its = itemsOf(h.r.t), a = Math.min(...its.filter(i => E.sel.has(i.id)).map(i => i.start), it.start), b = Math.max(...its.filter(i => E.sel.has(i.id)).map(E.end), E.end(it));
        for (const i of its) if (i.start >= a - 1e-6 && E.end(i) <= b + 1e-6) E.sel.add(i.id);
        E.emitSel(); return;
      }
      if (!E.sel.has(it.id)) { E.sel.clear(); E.sel.add(it.id); E.selMarker = null; E.emitSel(); }
      if (locked(it)) return;
      if (h.kind === "trans") { E.focusSection && E.focusSection("transition"); return; }
      if (h.kind === "kf") { E.pv.seek(it.start + h.k.t); tl.drag = { kind: "kf", it, prop: h.prop, k: h.k, orig: h.k.t, sx: x, moved: false, kfJson: JSON.stringify(it.kf) }; return; }
      if (h.kind === "fade") { tl.drag = { kind: "fade", it, side: h.side, orig: h.side === "in" ? (it.fadeIn || 0) : (it.fadeOut || 0), sx: x, moved: false }; return; }
      if (h.kind === "trim") { tl.drag = { kind: "trim", it, edge: h.edge, sx: x, orig: snapshot(it), moved: false }; return; }
      const ids = [...E.sel].filter(id => { const i = E.item(id); return i && !locked(i); });
      tl.drag = { kind: "move", it, ids, sx: x, sy: y, origs: ids.map(id => snapshot(E.item(id))), row: h.r, moved: false, grabLt: h.lt };
      return;
    }
    // empty space: drag pans the timeline (a click clears the selection and moves the playhead there);
    // Shift+drag draws a selection box (Ctrl+Shift / Ctrl adds to the selection)
    if (!(e.ctrlKey || e.shiftKey)) { startPan(e, { x }); return; }
    if (!e.ctrlKey) { E.sel.clear(); E.selMarker = null; E.emitSel(); }
    tl.drag = { kind: "marquee", sx: x, sy: y, x, y, base: new Set(E.sel), moved: false };
  }
  const snapshot = (it) => ({ id: it.id, start: it.start, dur: it.dur, in: it.in, track: it.__cap || it.track, kf: it.kf ? JSON.parse(JSON.stringify(it.kf)) : null, ramp: it.ramp ? JSON.parse(JSON.stringify(it.ramp)) : null });
  function restore(o) { const it = E.item(o.id); if (!it) return; it.start = o.start; it.dur = o.dur; if (o.in !== undefined) it.in = o.in; if (!it.__cap) it.track = o.track; if (o.kf) it.kf = o.kf; if (o.ramp) it.ramp = o.ramp; }

  function onMove(e) {
    const { x, y } = local(e), d = tl.drag;
    if (!d) { hover(x, y, e); return; }
    tl.canvas.style.cursor = d.kind === "trim" || d.kind === "fade" ? "ew-resize" : d.kind === "marquee" ? "crosshair" : d.kind === "scrub" ? "col-resize" : "grabbing";
    if (d.kind === "pan") { panMove(d, e); return; }
    if (d.kind === "scrub") { scrubMove(d, x, y, e); return; }
    if (Math.abs(x - d.sx) > 2 || (d.sy != null && Math.abs(y - d.sy) > 3)) d.moved = true;
    if (!d.moved) return;
    const pts = d.pts || (d.pts = snapPoints(new Set(d.ids || (d.it ? [d.it.id] : []))));
    tl.snapLine = null;
    if (d.kind === "marker") {
      let t = Math.max(0, d.orig + (x - d.sx) / tl.pps);
      const s = snapTo([t], pts.filter(p => p !== d.orig), e.altKey); if (s) { t = s.t; tl.snapLine = t; }
      d.m.t = E.snapFrame(t); tl.invalidate(); showTip(x, y, E.fmt(d.m.t, true)); return;
    }
    if (d.kind === "kf") {
      const it = d.it; let t = Math.max(0, Math.min(it.dur, d.orig + (x - d.sx) / tl.pps));
      d.k.t = Math.round(E.snapFrame(t) * 1e4) / 1e4; (it.kf[d.prop] || []).sort((a, b) => a.t - b.t);
      E.pv.seek(it.start + d.k.t); showTip(x, y, "Keyframe " + E.fmt(d.k.t, true)); tl.invalidate(); return;
    }
    if (d.kind === "fade") {
      const it = d.it, dt = (x - d.sx) / tl.pps * (d.side === "in" ? 1 : -1);
      const v = Math.max(0, Math.min(it.dur / 2, d.orig + dt));
      if (d.side === "in") it.fadeIn = Math.round(v * 100) / 100; else it.fadeOut = Math.round(v * 100) / 100;
      showTip(x, y, (d.side === "in" ? "Fade in " : "Fade out ") + v.toFixed(2) + " s"); E.pv.invalidate(); tl.invalidate(); return;
    }
    if (d.kind === "trim") { trimMove(d, x, e); showTip(x, y, (d.edge === "start" ? "In " : "Out ") + E.fmt(d.edge === "start" ? d.it.start : E.end(d.it), true) + "  ·  " + E.fmtFine(d.it.dur)); edgeScroll(x); return; }
    if (d.kind === "move") { moveMove(d, x, y, e); edgeScroll(x); return; }
    if (d.kind === "marquee") {
      d.x = x; d.y = y;
      const t0 = xToT(Math.min(d.sx, x)), t1 = xToT(Math.max(d.sx, x)), y0 = Math.min(d.sy, y), y1 = Math.max(d.sy, y);
      E.sel = new Set(d.base);
      for (const r of layout().rows) {
        const top = RULER + r.y - tl.y0; if (top + r.h < y0 || top > y1) continue;
        for (const it of itemsOf(r.t)) if (E.end(it) > t0 && it.start < t1) E.sel.add(it.id);
      }
      E.emitSel(true); tl.invalidate(); return;
    }
  }
  function trimMove(d, x, e) {
    const it = d.it, o = d.orig;
    restore(o);
    let t = (d.edge === "start" ? o.start : o.start + o.dur) + (x - d.sx) / tl.pps;
    const s = snapTo([t], d.pts, e.altKey); if (s) { t = s.t; tl.snapLine = t; }
    t = E.snapFrame(t);
    const k = E.kind(it), hasSrc = (k === "video" && !E.isHold(it)) || k === "audio";
    if (d.edge === "start") {
      t = Math.max(0, Math.min(t, o.start + o.dur - 0.05));
      let delta = t - o.start;
      if (hasSrc) {
        const sp = E.speedAt(it, 0), inP = +o.in || 0;
        let srcDelta = delta >= 0 ? E.srcOffset(it, delta) : delta * sp;
        if (inP + srcDelta < 0) { srcDelta = -inP; delta = -inP / sp; t = o.start + delta; }
        it.in = Math.max(0, inP + srcDelta);
      }
      it.start = t; it.dur = o.start + o.dur - t;
    } else {
      let nd = Math.max(0.05, t - o.start);
      if (hasSrc) nd = Math.min(nd, E.maxDur(it));
      it.dur = nd;
    }
    E.pv.invalidate(); tl.invalidate();
  }
  function moveMove(d, x, y, e) {
    for (const o of d.origs) restore(o);
    let dt = (x - d.sx) / tl.pps;
    // magnetic: snap the dragged group's edges
    const times = []; for (const o of d.origs) { times.push(o.start + dt, o.start + o.dur + dt); }
    const s = snapTo(times, d.pts, e.altKey);
    if (s) { dt += s.delta; tl.snapLine = s.t; }
    const minStart = Math.min(...d.origs.map(o => o.start));
    if (minStart + dt < 0) dt = -minStart;
    dt = Math.round(dt * E.fps()) / E.fps();
    // track change (single item): the row under the pointer, if compatible
    let track = null;
    if (d.origs.length === 1 && !d.it.__cap) {
      const r = rowAt(y);
      if (r && r.t.id !== d.it.track && compatible(d.it, r.t)) track = r.t.id;
    }
    for (const o of d.origs) {
      const it = E.item(o.id); if (!it) continue;
      it.start = Math.max(0, o.start + dt);
      if (track && it === d.it) it.track = track;
    }
    d.dt = dt; d.track = track;
    showTip(x, y, E.fmt(d.it.start, true) + (dt >= 0 ? "  (+" : "  (−") + Math.abs(dt).toFixed(2) + " s)");
    E.pv.invalidate(); tl.invalidate();
  }
  const compatible = (it, t) => it.__cap ? t.kind === "captions" : (E.kind(it) === "audio") === (t.kind === "audio") && t.kind !== "captions" && !t.locked;
  function edgeScroll(x) {
    const m = 30; let v = 0;
    if (x < m) v = -(m - x); else if (x > tl.W - m) v = x - (tl.W - m);
    if (!v) return;
    tl.x0 += v * 0.4 / tl.pps; clampScroll(); tl.invalidate();
  }

  async function onUp(e) {
    const d = tl.drag; tl.drag = null; tl.snapLine = null; hideTip();
    { const p = local(e); hover(p.x, p.y, e); }   // back to the hover cursor (hand / arrow) after a drag
    try { tl.canvas.releasePointerCapture(e.pointerId); } catch {}
    if (!d) return;
    tl.invalidate();
    if (d.kind === "scrub") {
      // ease back to the zoom from before the hold; the playhead keeps its new time and screen spot
      if (d.zoomed) tl.zoomTo(d.prevPps, tToX(E.pv.now()), true);
      return;
    }
    if (d.kind === "pan") {
      if (d.moved) panEnd(d);
      else if (d.click) { E.sel.clear(); E.selMarker = null; E.emitSel(); E.pv.seek(E.snapFrame(Math.max(0, xToT(d.click.x)))); }
      return;
    }
    if (d.kind === "marker") {
      if (d.moved) { const t = d.m.t; d.m.t = d.orig; await E.apply({ op: "update_marker", id: d.m.id, set: { t } }, "Move marker"); }
      else E.pv.seek(d.m.t);
      return;
    }
    if (!d.moved) {
      if (d.kind === "move" && !e.ctrlKey && !e.shiftKey && E.sel.size > 1) { E.sel.clear(); E.sel.add(d.it.id); E.emitSel(); }
      if (d.kind === "move" || d.kind === "trim") { const { x } = local(e); E.pv.seek(E.snapFrame(Math.max(0, xToT(x)))); }
      return;
    }
    if (d.kind === "kf") {
      const kf = d.it.kf; d.it.kf = JSON.parse(d.kfJson);
      await E.apply({ op: "update_item", id: d.it.id, set: { kf } }, "Move keyframe");
      return;
    }
    if (d.kind === "fade") {
      const v = d.side === "in" ? d.it.fadeIn : d.it.fadeOut;
      if (d.side === "in") d.it.fadeIn = d.orig; else d.it.fadeOut = d.orig;
      const set = d.side === "in" ? { fadeIn: v } : { fadeOut: v };
      const r = d.it.__cap ? null : await E.apply({ op: "update_item", id: d.it.id, set }, d.side === "in" ? "Fade in" : "Fade out");
      if (!r || !r.ok) E.pv.invalidate();
      return;
    }
    if (d.kind === "trim") {
      const it = d.it, o = d.orig;
      const op = d.edge === "start" ? { op: "trim_item", id: it.id, edge: "start", t: it.start } : { op: "trim_item", id: it.id, edge: "end", t: E.end(it) };
      restore(o);
      const r = await E.apply(op, "Trim");
      if (!r || !r.ok) { E.pv.invalidate(); tl.invalidate(); }
      return;
    }
    if (d.kind === "move") {
      const ops = [];
      for (const o of d.origs) {
        const it = E.item(o.id); if (!it) continue;
        const op = { op: "move_item", id: it.id, start: Math.round(it.start * 1e6) / 1e6 };
        if (!it.__cap && it.track !== o.track) op.track = it.track;
        if (Math.abs(it.start - o.start) > 1e-9 || op.track) ops.push(op);
      }
      for (const o of d.origs) restore(o);
      if (ops.length) { const r = await E.apply(ops, ops.length > 1 ? "Move " + ops.length + " items" : "Move"); if (!r || !r.ok) { E.pv.invalidate(); tl.invalidate(); } }
      return;
    }
  }

  function onDbl(e) {
    const { x, y } = local(e), h = hit(x, y);
    if (h.kind === "marker") { E.editMarker && E.editMarker(h.m); return; }
    if (h.kind === "ruler") { E.apply({ op: "add_marker", t: E.snapFrame(xToT(x)) }, "Add marker"); return; }
    if (h.kind === "item" || h.kind === "trim") {
      const k = E.kind(h.it);
      if (k === "text" || k === "caption") E.focusSection && E.focusSection(k === "text" ? "text" : "caption", true);
      else if (k === "shape" || k === "region") E.focusSection && E.focusSection(k, false);
      else if (h.kind === "item") { E.pv.seek(E.snapFrame(xToT(x))); }
    }
  }

  function hover(x, y, e) {
    const h = hit(x, y);
    let cur = "";
    if (tl.tool === "razor" && (h.kind === "item" || h.kind === "trim")) cur = "crosshair";
    else if (h.kind === "trim") cur = "ew-resize";
    else if (h.kind === "fade" || h.kind === "kf" || h.kind === "marker") cur = "pointer";
    else if (h.kind === "item") cur = locked(h.it) ? "not-allowed" : "grab";
    else if (h.kind === "ruler" || h.kind === "playhead") cur = "col-resize";
    else if (h.kind === "empty") cur = "grab";
    if (E.spaceHeld) cur = "grab";
    tl.canvas.style.cursor = cur;
    const key = h.kind + ":" + (h.it ? h.it.id : h.m ? h.m.id : "") + ":" + (h.edge || h.side || (h.k ? h.k.t : ""));
    if (tl.hoverKey !== key) { tl.hoverKey = key; tl.hover = h; tl.invalidate(); }
    tl.hoverX = tl.tool === "razor" ? x : null;
    if (tl.tool === "razor") tl.invalidate();
    if (h.kind === "marker") showTip(x, y, (h.m.label || "Marker") + "  ·  " + E.fmt(h.m.t, true) + "  ·  double-click to rename");
    else if (h.kind === "fade") showTip(x, y, "Drag to fade " + (h.side === "in" ? "in" : "out"));
    else if (h.kind === "kf") showTip(x, y, h.prop + " keyframe · " + (h.k.ease || "linear") + " · drag to move");
    else if (h.kind === "trans") showTip(x, y, h.it.trans.type + " · " + h.it.trans.dur.toFixed(2) + " s");
    else if (h.kind === "trim") showTip(x, y, h.edge === "start" ? "Trim start" : "Trim end");
    else hideTip();
  }
  function showTip(x, y, text) { const t = tl.tip; t.textContent = text; t.hidden = false; t.style.transform = `translate(${Math.round(Math.min(x + 12, tl.W - 220))}px, ${Math.round(Math.max(2, y - 30))}px)`; }
  function hideTip() { if (tl.tip && !tl.tip.hidden) tl.tip.hidden = true; }

  // ── context menu ──
  function onContext(e) {
    e.preventDefault();
    const { x, y } = local(e), h = hit(x, y);
    const t = E.snapFrame(Math.max(0, xToT(x)));
    const items = [];
    if (h.kind === "marker") {
      items.push(["Rename marker", () => E.editMarker && E.editMarker(h.m)]);
      items.push(["Delete marker", () => E.apply({ op: "delete_marker", id: h.m.id })]);
    } else if (h.it) {
      if (!E.sel.has(h.it.id)) { E.sel.clear(); E.sel.add(h.it.id); E.emitSel(); }
      const ids = [...E.sel];
      if (t > h.it.start && t < E.end(h.it)) items.push(["Split here  (S)", () => E.apply({ op: "split_item", id: h.it.id, t }, "Split")]);
      if ((E.kind(h.it) === "video" || E.kind(h.it) === "image") && E.openCropDialog) items.push(["Crop and resize…", () => E.openCropDialog(h.it)]);
      items.push(["Duplicate  (Ctrl+D)", () => E.apply({ op: "duplicate_items", ids }, "Duplicate")]);
      if (E.kind(h.it) === "video" && !E.isHold(h.it) && t >= h.it.start && t < E.end(h.it))
        items.push(["Freeze frame here (2 s)", () => E.apply({ op: "freeze_frame", id: h.it.id, t, hold: 2 }, "Freeze frame")]);
      if (E.kind(h.it) === "video") {
        items.push(["Phone layout from two crops", () => E.apply({ op: "phone_layout", id: h.it.id }, "Phone layout")]);
        items.push(["Generate captions", () => E.generateCaptions && E.generateCaptions(h.it)]);
      }
      if (E.isVisual(h.it) && E.kind(h.it) !== "region") {
        items.push(["Fade transition from previous", () => E.apply({ op: "set_transition", id: h.it.id, type: "fade", dur: 0.5 }, "Transition")]);
        if (h.it.trans) items.push(["Remove transition", () => E.apply({ op: "set_transition", id: h.it.id, type: "none" })]);
      }
      if (E.isVisual(h.it)) items.push(["Add keyframe here  (Shift+K)", () => E.addKeyframeAt && E.addKeyframeAt(h.it, t)]);
      items.push(["Delete  (Del)", () => E.apply({ op: "delete_items", ids })]);
      if (E.rippleDelete) items.push(["Ripple delete  (Shift+Del)", () => E.rippleDelete()]);
    } else {
      items.push(["Add marker here  (M)", () => E.apply({ op: "add_marker", t }, "Add marker")]);
      items.push(["Add text here  (T)", () => E.addText && E.addText(t)]);
      items.push(["Add photo here…", () => E.pickPhoto && E.pickPhoto(t)]);
      items.push(["Paste image here  (Ctrl+V)", () => E.pasteImage && E.pasteImage(t)]);
      items.push(["Fit project  (Shift+Z)", () => tl.fit(true)]);
    }
    E.menu(e.clientX, e.clientY, items);
  }

  /** A phone override that only sizes the item for 9:16 in the same place (a sticker's own phone box: centred, same
   *  height) is not a phone layout of its own: no "Phone ·" tag. */
  function samePlace(it, ph) {
    if (ph.crop || ph.fit || ph.hidden || !ph.box) return false;
    const a = it.box || { x: 0, y: 0, w: 1, h: 1 }, b = ph.box;
    return Math.abs((a.x + a.w / 2) - (b.x + b.w / 2)) < 0.005 && Math.abs((a.y + a.h / 2) - (b.y + b.h / 2)) < 0.005 && Math.abs(a.h - b.h) < 0.005;
  }
  // ── drops from the bin (HTML5 drag) ──
  function onDragOver(e) {
    if (!E.dragMedia) return;
    e.preventDefault(); e.dataTransfer.dropEffect = "copy";
    const { x, y } = local(e);
    const m = E.dragMedia, isAudio = m.kind === "audio";
    let r = rowAt(y);
    if (!r || (r.t.kind === "audio") !== isAudio || r.t.kind === "captions") r = null;
    // a picture dropped above the top video track (ruler, captions row) starts a new track there
    const topVid = !isAudio && layout().rows.find(x => (x.t.kind || "video") === "video");
    const newTrack = !isAudio && !r && (!topVid || y < RULER + topVid.y - tl.y0);
    let t = Math.max(0, xToT(x));
    const dur = m.kind === "image" && E.videoUnder && E.videoUnder(E.snapFrame(t)) ? E.STICKER.dur : m.dur || 5;   // over a video a photo is a 3 s sticker
    const s = snapTo([t, t + dur], snapPoints(new Set()), e.altKey); if (s) { t += s.delta; tl.snapLine = s.t; } else tl.snapLine = null;
    tl.dropGhost = { t: E.snapFrame(Math.max(0, t)), dur, track: r ? r.t.id : null, newTrack, kind: m.kind, name: m.name };
    tl.invalidate();
  }
  function onDrop(e) {
    if (!E.dragMedia || !tl.dropGhost) return;
    e.preventDefault();
    const g = tl.dropGhost; tl.dropGhost = null; tl.snapLine = null; tl.invalidate();
    const m = E.dragMedia.external ? Object.assign({ files: [...e.dataTransfer.files] }, E.dragMedia) : E.dragMedia;   // from outside: the files come with the drop
    E.addMedia && E.addMedia(m, g.t, g.newTrack ? "+new" : g.track);
    E.dragMedia = null;
  }

  // ── track headers (DOM) ──
  function renderHeads() {
    if (!tl.heads) return;
    const lay = layout();
    const sig = JSON.stringify(lay.rows.map(r => [r.t.id, r.t.name, r.t.muted, r.t.solo, r.t.hidden, r.t.locked, r.h]));
    if (sig === tl._headSig) { syncHeads(); return; }
    tl._headSig = sig;
    tl.heads.innerHTML = lay.rows.map(r => {
      const t = r.t, k = t.kind || "video";
      const btn = (cls, on, title, ico) => `<button class="ed-th-btn ${cls}${on ? " on" : ""}" title="${title}">${ico}</button>`;
      const ph = (cls) => `<span class="ed-th-btn ed-th-ph ${cls}-ph" aria-hidden="true"></span>`;
      return `<div class="ed-th ed-th-${k}" data-id="${E.esc(t.id)}" style="height:${r.h}px;top:${r.y}px">`
        + `<span class="ed-th-ico">${k === "audio" ? ICO.note : k === "captions" ? ICO.cc : ICO.film}</span>`
        + `<span class="ed-th-name" title="Double-click to rename">${E.esc(t.name || t.id)}</span>`
        // fixed slots on every row (mute | solo | visibility | lock); an empty placeholder keeps the columns aligned
        + (k !== "captions" ? btn("th-mute", t.muted, "Mute this track", t.muted ? ICO.muted : ICO.speaker) : ph("th-mute"))
        + (k !== "captions" ? btn("th-solo", t.solo, "Solo: hear only soloed tracks", "S") : ph("th-solo"))
        + (k !== "audio" ? btn("th-hide", t.hidden, "Hide this track in the picture", t.hidden ? ICO.eyeOff : ICO.eye) : ph("th-hide"))
        + btn("th-lock", t.locked, "Lock: no edits on this track", t.locked ? ICO.lock : ICO.unlock)
        + `</div>`;
    }).join("") + `<div style="height:${lay.total + 40}px"></div>`;
    tl.heads.querySelectorAll(".ed-th").forEach(row => {
      const id = row.dataset.id, t = () => E.track(id);
      const set = (k) => { const tr = t(); if (tr) E.apply({ op: "update_track", id, set: { [k]: !tr[k] } }, ({ muted: "Mute", solo: "Solo", hidden: "Hide", locked: "Lock" })[k] + " track"); };
      row.querySelector(".th-mute") && row.querySelector(".th-mute").addEventListener("click", () => set("muted"));
      row.querySelector(".th-solo") && row.querySelector(".th-solo").addEventListener("click", () => set("solo"));
      row.querySelector(".th-hide") && row.querySelector(".th-hide").addEventListener("click", () => set("hidden"));
      row.querySelector(".th-lock").addEventListener("click", () => set("locked"));
      const nm = row.querySelector(".ed-th-name");
      nm.addEventListener("dblclick", () => E.inlineEdit(nm, t() ? t().name : "", (v) => v && E.apply({ op: "update_track", id, set: { name: v } }, "Rename track")));
      row.addEventListener("contextmenu", (e) => {
        e.preventDefault();
        const tr = t(); if (!tr) return;
        const idx = E.tracks().indexOf(tr);
        E.menu(e.clientX, e.clientY, [
          ["Rename", () => E.inlineEdit(nm, tr.name, (v) => v && E.apply({ op: "update_track", id, set: { name: v } }, "Rename track"))],
          tr.kind === "video" ? ["Move up (in front)", () => E.apply({ op: "move_track", id, index: Math.min(E.tracks().length - 1, idx + 1) })] : null,
          tr.kind === "video" ? ["Move down (behind)", () => E.apply({ op: "move_track", id, index: Math.max(0, idx - 1) })] : null,
          ["Delete track", () => E.apply({ op: "delete_track", id })],
        ].filter(Boolean));
      });
    });
    syncHeads();
  }
  function syncHeads() { if (tl.heads) tl.heads.style.transform = `translateY(${-tl.y0}px)`; }
  tl.renderHeads = renderHeads;

  // ── drawing ──
  tl.invalidate = () => { tl.dirty = true; };
  let _lastLoop = 0;
  function loop(now) {
    requestAnimationFrame(loop);
    now = now || performance.now();
    const fdt = _lastLoop ? Math.min(50, now - _lastLoop) : 16.7; _lastLoop = now;
    if (tl.drag && tl.drag.kind === "scrub") scrubTick(tl.drag, now, fdt);
    if (tl.glide) glideTick(now);
    // zoom animation
    if (Math.abs(tl.target - tl.pps) > 1e-4 * tl.target) {
      tl.pps += (tl.target - tl.pps) * 0.28;
      if (Math.abs(tl.target - tl.pps) < 1e-3 * tl.target) tl.pps = tl.target;
      tl.x0 = tl.fitting ? tl.x0 + (0 - tl.x0) * 0.3 : tl.anchorT - tl.anchorX / tl.pps;
      clampScroll(); tl.dirty = true;
      if (tl.zoomEl && document.activeElement !== tl.zoomEl) tl.zoomEl.value = ppsToSlider(tl.pps);
    } else if (tl.fitting) { tl.fitting = false; tl.x0 = 0; }
    // API highlights fade out
    if (tl.flash.size) tl.dirty = true;
    if (!tl.dirty || !tl.canvas || tl.canvas.closest("[hidden]") || !E.P) return;
    tl.dirty = false;
    draw();
  }
  const COL = {
    bg: "#0d0f14", row: "#12151c", rowAlt: "#141820", ruler: "#10131a", tick: "#3a4150", text: "#9aa3b5", textHi: "#e8ecf4",
    video: "#3b6fe0", image: "#7a54d6", text_: "#d0832c", audio: "#1e9e7a", caption: "#c2a43a", sel: "#ffffff", play: "#ff4d5e",
    shape: "#c2456b", region: "#4f6f86", hold: "#2f5bb8", fx: "#ff7aa8",
    snap: "#ffd23f", marker: "#ffb030", trans: "rgba(255,255,255,.85)", kf: "#ffd23f",
  };
  const thumbs = new Map();
  function thumbImg(name) {
    if (!name || !window.SC) return null;
    let im = thumbs.get(name);
    if (!im) {
      const url = SC.thumb(name);
      if (!url) { SC.ensureThumb(name); return null; }
      im = new Image(); im.onload = () => tl.invalidate(); im.src = url; thumbs.set(name, im);
    }
    return im.complete && im.naturalWidth ? im : null;
  }
  function draw() {
    const c = tl.ctx, dpr = tl.dpr, W = tl.W, H = tl.H;
    c.setTransform(dpr, 0, 0, dpr, 0, 0);
    c.fillStyle = COL.bg; c.fillRect(0, 0, W, H);
    const lay = layout(), T = E.pv.now(), t0 = xToT(0), t1 = xToT(W), dur = E.duration();
    // rows
    c.save(); c.beginPath(); c.rect(0, RULER, W, H - RULER); c.clip();
    lay.rows.forEach((r, i) => {
      const top = RULER + r.y - tl.y0; if (top > H || top + r.h < RULER) return;
      c.fillStyle = r.t.kind === "audio" ? "#10161a" : r.t.kind === "captions" ? "#16150f" : (i % 2 ? COL.rowAlt : COL.row);
      c.fillRect(0, top, W, r.h);
      if (r.t.locked) { c.fillStyle = "rgba(255,255,255,.025)"; for (let x = -((tl.x0 * tl.pps) % 12); x < W; x += 12) c.fillRect(x, top, 1, r.h); }
    });
    // project end shading
    if (dur > 0) { const xe = tToX(dur); if (xe < W) { c.fillStyle = "rgba(0,0,0,.28)"; c.fillRect(Math.max(0, xe), RULER, W, H); } }
    for (const r of lay.rows) {
      const top = RULER + r.y - tl.y0; if (top > H || top + r.h < RULER) continue;
      const its = itemsOf(r.t).filter(it => E.end(it) >= t0 && it.start <= t1);
      // selected on top
      its.sort((a, b) => (E.sel.has(a.id) ? 1 : 0) - (E.sel.has(b.id) ? 1 : 0));
      for (const it of its) drawItem(c, it, r, top);
    }
    // drop ghost
    if (tl.dropGhost && tl.dropGhost.track) {
      const r = lay.rows.find(x => x.t.id === tl.dropGhost.track);
      if (r) { const top = RULER + r.y - tl.y0; c.fillStyle = "rgba(255,255,255,.14)"; c.strokeStyle = "rgba(255,255,255,.7)"; c.setLineDash([4, 3]); E.roundRect(c, tToX(tl.dropGhost.t), top + 2, Math.max(4, tl.dropGhost.dur * tl.pps), r.h - 4, 5); c.fill(); c.stroke(); c.setLineDash([]); }
    }
    // marquee
    const d = tl.drag;
    if (d && d.kind === "marquee" && d.moved) {
      c.fillStyle = "rgba(120,160,255,.12)"; c.strokeStyle = "rgba(140,180,255,.8)"; c.lineWidth = 1;
      c.fillRect(Math.min(d.sx, d.x), Math.min(d.sy, d.y), Math.abs(d.x - d.sx), Math.abs(d.y - d.sy));
      c.strokeRect(Math.min(d.sx, d.x) + 0.5, Math.min(d.sy, d.y) + 0.5, Math.abs(d.x - d.sx), Math.abs(d.y - d.sy));
    }
    c.restore();
    drawRuler(c, W, T);
    // drop ghost for a new track above the top video track: a line where the track appears + the clip's span
    if (tl.dropGhost && tl.dropGhost.newTrack) {
      const tv = lay.rows.find(x => (x.t.kind || "video") === "video");
      const ly = Math.max(RULER, tv ? RULER + tv.y - tl.y0 : RULER) + 0.5, gh = 18, gy = ly - gh - 1;
      const gx = tToX(tl.dropGhost.t), gw = Math.max(4, tl.dropGhost.dur * tl.pps);
      c.strokeStyle = COL.snap; c.lineWidth = 2; c.beginPath(); c.moveTo(0, ly); c.lineTo(W, ly); c.stroke();
      c.fillStyle = "rgba(255,210,63,.22)"; c.strokeStyle = COL.snap; c.lineWidth = 1; c.setLineDash([4, 3]);
      E.roundRect(c, gx, gy, gw, gh, 4); c.fill(); c.stroke(); c.setLineDash([]);
      c.font = "600 10.5px 'Segoe UI', sans-serif"; c.textBaseline = "middle"; c.fillStyle = "#fff";
      c.fillText("New track", Math.max(4, gx) + 6, gy + gh / 2);
    }
    // snap guide
    if (tl.snapLine != null) {
      const x = Math.round(tToX(tl.snapLine)) + 0.5;
      c.strokeStyle = COL.snap; c.lineWidth = 1; c.setLineDash([5, 4]); c.beginPath(); c.moveTo(x, 0); c.lineTo(x, H); c.stroke(); c.setLineDash([]);
    }
    // razor guide
    if (tl.tool === "razor" && tl.hoverX != null) { c.strokeStyle = "rgba(255,255,255,.6)"; c.beginPath(); c.moveTo(tl.hoverX + 0.5, RULER); c.lineTo(tl.hoverX + 0.5, H); c.stroke(); }
    // playhead
    const px = Math.round(tToX(T)) + 0.5;
    if (px >= -10 && px <= W + 10) {
      c.strokeStyle = COL.play; c.lineWidth = 1.5; c.beginPath(); c.moveTo(px, RULER - 6); c.lineTo(px, H); c.stroke();
      c.fillStyle = COL.play; c.beginPath(); c.moveTo(px - 6, RULER - 12); c.lineTo(px + 6, RULER - 12); c.lineTo(px + 6, RULER - 6); c.lineTo(px, RULER); c.lineTo(px - 6, RULER - 6); c.closePath(); c.fill();
    }
  }
  function niceStep(minSec) {
    const fps = E.fps();
    const steps = [1 / fps, 2 / fps, 5 / fps, 10 / fps, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1800, 3600];
    for (const s of steps) if (s >= minSec) return s;
    return 3600;
  }
  function drawRuler(c, W, T) {
    c.fillStyle = COL.ruler; c.fillRect(0, 0, W, RULER);
    c.fillStyle = "#1f2430"; c.fillRect(0, RULER - 1, W, 1);
    const major = niceStep(90 / tl.pps), fps = E.fps();
    const minor = major <= 1 / fps * 1.01 ? major : niceStep(major / 5 > 1 / fps ? major / 5 : 1 / fps);
    const t0 = Math.floor(xToT(0) / minor) * minor, t1 = xToT(W);
    c.font = "10.5px 'Segoe UI', sans-serif"; c.textBaseline = "top"; c.fillStyle = COL.text;
    for (let t = t0, n = 0; t <= t1 && n < 4000; t += minor, n++) {
      const x = Math.round(tToX(t)) + 0.5;
      const isMajor = Math.abs(t / major - Math.round(t / major)) < 1e-6;
      c.fillStyle = isMajor ? "#5a6377" : "#2e3442"; c.fillRect(x, isMajor ? RULER - 12 : RULER - 6, 1, isMajor ? 12 : 6);
      if (isMajor && t >= -1e-9) {
        c.fillStyle = COL.text;
        const frames = major < 1;
        c.fillText(frames ? (Math.abs(t - Math.round(t)) < 1e-6 ? E.fmt(t) : (Math.round((t % 1) * fps) + "f")) : E.fmt(t), x + 4, 4);
      }
    }
    // markers
    for (const m of (E.P && E.P.markers) || []) {
      const x = Math.round(tToX(m.t)) + 0.5; if (x < -20 || x > W + 20) continue;
      const on = E.selMarker === m.id;
      c.fillStyle = m.color || COL.marker;
      c.beginPath(); c.moveTo(x - 5, 2); c.lineTo(x + 5, 2); c.lineTo(x + 5, 10); c.lineTo(x, 15); c.lineTo(x - 5, 10); c.closePath(); c.fill();
      if (on) { c.strokeStyle = "#fff"; c.lineWidth = 1.5; c.stroke(); }
      c.globalAlpha = 0.45; c.fillRect(x - 0.5, 15, 1, RULER - 15); c.globalAlpha = 1;
      if (m.label && tl.pps > 2) { c.fillStyle = "#e9d7b0"; c.font = "10px 'Segoe UI', sans-serif"; c.fillText(m.label.slice(0, 24), x + 7, 3); c.font = "10.5px 'Segoe UI', sans-serif"; }
    }
  }
  function itemColor(it) {
    const k = E.kind(it);
    if (k === "video" && E.isHold(it)) return COL.hold;
    return k === "video" ? COL.video : k === "image" ? COL.image : k === "text" ? COL.text_ : k === "audio" ? COL.audio : k === "shape" ? COL.shape : k === "region" ? COL.region : COL.caption;
  }
  const SHAPE_NAME = { rect: "Box", ellipse: "Circle", line: "Line", arrow: "Arrow" };
  function drawItem(c, it, r, top) {
    let x1 = tToX(it.start), x2 = tToX(E.end(it));
    const y = top + 2, h = r.h - 4, w = Math.max(2, x2 - x1);
    const sel = E.sel.has(it.id), hov = tl.hover && tl.hover.it === it;
    const col = itemColor(it), k = E.kind(it);
    const tr = E.track(it.__cap || it.track);
    c.save();
    E.roundRect(c, x1, y, w, h, 5); c.clip();
    c.fillStyle = col; c.globalAlpha = tr && (tr.hidden || tr.muted) ? 0.45 : 0.9; c.fillRect(x1, y, w, h); c.globalAlpha = 1;
    // content
    if (k === "video" || k === "image") {
      const im = k === "video" ? thumbImg(it.clip) : imageThumb(it);
      if (im && w > 16) {
        const th = h - 16, tw = Math.max(8, th * im.naturalWidth / im.naturalHeight);
        c.globalAlpha = 0.55;
        const vx0 = Math.max(x1, 0), vx1 = Math.min(x2, tl.W);
        for (let x = x1 + Math.floor((vx0 - x1) / tw) * tw; x < vx1; x += tw) c.drawImage(im, x, y + 14, tw, th);
        c.globalAlpha = 1;
      }
      if (k === "video") drawSideWaves(c, it, x1, y, w, h);
    } else if (k === "audio") drawWave(c, E.pv.buffer(E.mediaUrlSync(it.src)), it, x1, y + 14, w, h - 16, "rgba(220,255,240,.75)", it.vol == null ? 1 : it.vol);
    // fades (shaded triangles)
    if (k !== "caption") {
      c.fillStyle = "rgba(0,0,0,.35)";
      if (it.fadeIn > 0) { c.beginPath(); c.moveTo(x1, y); c.lineTo(x1 + it.fadeIn * tl.pps, y); c.lineTo(x1, y + h); c.closePath(); c.fill(); }
      if (it.fadeOut > 0) { c.beginPath(); c.moveTo(x2, y); c.lineTo(x2 - it.fadeOut * tl.pps, y); c.lineTo(x2, y + h); c.closePath(); c.fill(); }
    }
    // label
    c.fillStyle = "rgba(0,0,0,.35)"; c.fillRect(x1, y, w, 14);
    c.fillStyle = "#fff"; c.font = "600 10.5px 'Segoe UI', sans-serif"; c.textBaseline = "middle";
    const lx = Math.max(x1 + 5, 4);
    let label = k === "caption" ? (it.text || "…") : k === "text" ? "T  " + ((it.text && it.text.value) || "").split("\n")[0]
      : k === "shape" ? "◆  " + (SHAPE_NAME[(it.shape && it.shape.kind) || "rect"] || "Shape")
      : k === "region" ? "▦  " + ((it.region && it.region.mode) === "pixelate" ? "Pixelate" : "Blur")
      : (it.name || (it.clip ? SC.clipTitle(it.clip) : fileName(it.src)));
    if (E.isHold(it)) label = "❚❚ Freeze  " + label;
    const sp = it.ramp && it.ramp.length ? "ramp" : (it.speed && Math.abs(it.speed - 1) > 1e-3 ? (it.speed + "×") : "");
    if (sp) label = "⏱ " + sp + "  " + label;
    if (it.variants && ((it.variants.phone && !samePlace(it, it.variants.phone)) || (it.variants.main && it.variants.main.hidden))) label = "Phone · " + label;
    if (k === "caption") { c.font = "11px 'Segoe UI', sans-serif"; c.fillText(label, lx, y + h / 2 + 2, Math.max(0, x2 - lx - 6)); }
    else c.fillText(label, lx, y + 7.5, Math.max(0, x2 - lx - 6));
    // keyframes strip
    if (it.kf) {
      for (const prop of ["box", "crop", "opacity"]) for (const kk of (it.kf[prop] || [])) {
        const kx = tToX(it.start + kk.t), ky = y + h - 5;
        const on = tl.drag && tl.drag.k === kk;
        c.fillStyle = prop === "opacity" ? "#9be7ff" : prop === "crop" ? "#ffd23f" : "#ff9d5c";
        c.beginPath(); c.moveTo(kx, ky - 4); c.lineTo(kx + 4, ky); c.lineTo(kx, ky + 4); c.lineTo(kx - 4, ky); c.closePath(); c.fill();
        if (on) { c.strokeStyle = "#fff"; c.stroke(); }
      }
    }
    // camera effects (shake / punch / flash) as small bars over their time
    if (it.fx && it.fx.length) {
      for (const f of it.fx) {
        const ty = String(f.type || ""), d = Math.max(0.05, +f.dur || (ty === "punch" ? 0.6 : ty === "flash" ? 0.35 : 1));
        const fx0 = tToX(it.start + Math.max(0, +f.t || 0)), fx1 = tToX(it.start + Math.min(it.dur, (+f.t || 0) + d));
        if (fx1 <= fx0) continue;
        c.fillStyle = COL.fx; c.globalAlpha = 0.85; c.fillRect(fx0, y + 15, Math.max(2, fx1 - fx0), 3); c.globalAlpha = 1;
      }
    }
    // ramp curve
    if (it.ramp && it.ramp.length > 1 && w > 20) {
      c.strokeStyle = "rgba(255,255,255,.8)"; c.lineWidth = 1.2; c.beginPath();
      const yv = (v) => y + h - 4 - (Math.log(v / 0.1) / Math.log(40)) * (h - 20);
      for (let x = Math.max(x1, 0); x <= Math.min(x2, tl.W); x += 3) { const v = E.speedAt(it, xToT(x) - it.start); x === Math.max(x1, 0) ? c.moveTo(x, yv(v)) : c.lineTo(x, yv(v)); }
      c.stroke();
    }
    // clip bookmarks (from the clip page) inside the used range
    if (k === "video" && it.clip && window.SC) {
      for (const b of SC.bookmarks(it.clip)) {
        const bt = typeof b === "number" ? b : +b.t; if (!(bt >= 0)) continue;
        const tt = timeOfSource(it, bt); if (tt == null) continue;
        const bx = tToX(tt); c.fillStyle = "#ffd23f"; c.beginPath(); c.arc(bx, y + 18, 3, 0, Math.PI * 2); c.fill();
      }
    }
    c.restore();
    // transition bowtie
    if (it.trans && it.trans.dur > 0) {
      const tw = it.trans.dur * tl.pps, cy = y + h / 2;
      c.fillStyle = COL.trans; c.globalAlpha = 0.85;
      c.beginPath(); c.moveTo(x1, y + 4); c.lineTo(x1 + tw, y + h - 4); c.lineTo(x1 + tw, y + 4); c.lineTo(x1, y + h - 4); c.closePath(); c.globalAlpha = 0.22; c.fill(); c.globalAlpha = 1;
      c.strokeStyle = "rgba(255,255,255,.9)"; c.lineWidth = 1; c.stroke();
      if (tw > 40) { c.fillStyle = "#fff"; c.font = "600 9.5px 'Segoe UI', sans-serif"; c.textAlign = "center"; c.fillText(it.trans.type, x1 + tw / 2, cy); c.textAlign = "left"; }
    }
    // outline: selection / hover / API flash
    const fl = tl.flash.get(it.id);
    let flashA = 0;
    if (fl) { const age = (performance.now() - fl) / 1600; if (age >= 1) tl.flash.delete(it.id); else flashA = 1 - age; }
    if (sel || hov || flashA) {
      c.lineWidth = sel ? 2 : 1.2;
      c.strokeStyle = flashA ? `rgba(255,210,63,${0.4 + 0.6 * flashA})` : sel ? COL.sel : "rgba(255,255,255,.55)";
      E.roundRect(c, x1 + 0.5, y + 0.5, w - 1, h - 1, 5); c.stroke();
      if (sel && w > 24) { c.fillStyle = "#fff"; c.fillRect(x1 + 1, y + h / 2 - 8, 3, 16); c.fillRect(x2 - 4, y + h / 2 - 8, 3, 16); }
    }
    // fade handles
    if ((sel || hov) && k !== "caption" && w > 30) {
      c.fillStyle = "#fff"; c.strokeStyle = "rgba(0,0,0,.6)";
      for (const fx of [x1 + (it.fadeIn || 0) * tl.pps, x2 - (it.fadeOut || 0) * tl.pps]) { c.beginPath(); c.arc(fx, y + 3, 4, 0, Math.PI * 2); c.fill(); c.stroke(); }
    }
  }
  // timeline time where the item shows source second s (null when outside)
  function timeOfSource(it, s) {
    const a = +it.in || 0; if (s < a) return null;
    if (!(it.ramp && it.ramp.length)) { const t = it.start + (s - a) / E.speedAt(it, 0); return t <= E.end(it) ? t : null; }
    let lo = 0, hi = it.dur;
    if (E.srcOffset(it, hi) < s - a) return null;
    for (let i = 0; i < 30; i++) { const m = (lo + hi) / 2; if (E.srcOffset(it, m) < s - a) lo = m; else hi = m; }
    return it.start + lo;
  }
  const imgThumbs = new Map();
  function imageThumb(it) {
    const u = E.mediaUrlSync(it.src); if (!u) { E.mediaUrl(it.src).then(() => tl.invalidate()); return null; }
    let im = imgThumbs.get(u);
    if (!im) { im = new Image(); im.crossOrigin = "anonymous"; im.onload = () => tl.invalidate(); im.src = u; imgThumbs.set(u, im); }
    return im.complete && im.naturalWidth ? im : null;
  }
  function drawSideWaves(c, it, x1, y, w, h) {
    if (!it.audio || h < 30) return;
    const lanes = ["mic", "chat"].filter(k => it.audio[k] && it.audio[k].on && it.audio[k].path);
    lanes.forEach((k, i) => {
      const b = E.pv.buffer(E.pv.sideUrl(it, k));
      const lh = 10, ly = y + h - 12 - (lanes.length - 1 - i) * (lh + 1) - (it.kf ? KF_STRIP : 0);
      drawWave(c, b, it, x1, ly, w, lh, k === "mic" ? "rgba(140,255,200,.9)" : "rgba(160,190,255,.9)", it.audio[k].vol == null ? 1 : it.audio[k].vol);
    });
  }
  function drawWave(c, b, it, x1, y, w, h, color, vol) {
    if (!b || !b.peaks || h < 4) return;
    const p = b.peaks, mid = y + h / 2, amp = h / 2 * Math.min(2, vol);
    c.fillStyle = color;
    const xa = Math.max(x1, 0), xb = Math.min(x1 + w, tl.W);
    for (let x = xa; x < xb; x += 2) {
      const ta = E.srcTime(it, xToT(x)), tb = E.srcTime(it, xToT(x + 2));
      let i0 = Math.floor(ta * p.rate), i1 = Math.max(i0 + 1, Math.floor(tb * p.rate));
      let lo = 0, hi = 0;
      for (let i = i0; i < i1 && i < p.mn.length; i++) { if (i < 0) continue; if (p.mn[i] < lo) lo = p.mn[i]; if (p.mx[i] > hi) hi = p.mx[i]; }
      const a = Math.max(0.5, (hi - lo) / 2 * amp);
      c.fillRect(x, mid - a, 1.5, a * 2);
    }
  }
  const fileName = (p) => String(p || "").split(/[\\/]/).pop();
  E.fileName = fileName;

  // API changes: flash the changed items, bring them into view
  tl.flashIds = (ids) => {
    const now = performance.now(); let first = null;
    for (const id of ids || []) { const it = E.item(id); if (it) { tl.flash.set(id, now); if (!first || it.start < first.start) first = it; } }
    if (first) tl.reveal(first.start);
    tl.invalidate();
  };

  const svg = (d, extra) => `<svg viewBox="0 0 24 24" width="15" height="15" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round" ${extra || ""}>${d}</svg>`;
  const ICO = E.ICO = {
    cursor: svg('<path d="M5 3l14 8-6 2-2 6z"/>'),
    razor: svg('<circle cx="6" cy="6" r="3"/><circle cx="6" cy="18" r="3"/><path d="M20 4L8.1 15.9M14.5 14.5L20 20M8.1 8.1L12 12"/>'),
    magnet: svg('<path d="M6 3v8a6 6 0 0012 0V3"/><path d="M6 7h4M14 7h4"/>'),
    fit: svg('<path d="M4 9V4h5M20 9V4h-5M4 15v5h5M20 15v5h-5"/>'),
    film: svg('<rect x="3" y="5" width="18" height="14" rx="2"/><path d="M7 5v14M17 5v14"/>'),
    note: svg('<path d="M9 18V5l11-2v13"/><circle cx="6" cy="18" r="3"/><circle cx="17" cy="16" r="3"/>'),
    cc: svg('<rect x="3" y="5" width="18" height="14" rx="3"/><path d="M10 10.5a2 2 0 100 3M17 10.5a2 2 0 100 3"/>'),
    speaker: svg('<path d="M11 5L6 9H3v6h3l5 4z"/><path d="M15.5 8.5a5 5 0 010 7"/>'),
    muted: svg('<path d="M11 5L6 9H3v6h3l5 4z"/><path d="M22 9l-6 6M16 9l6 6"/>'),
    eye: svg('<path d="M2 12s3.5-7 10-7 10 7 10 7-3.5 7-10 7S2 12 2 12z"/><circle cx="12" cy="12" r="3"/>'),
    eyeOff: svg('<path d="M3 3l18 18M10.6 10.6a3 3 0 004.2 4.2M9.9 5.1A10 10 0 0122 12s-1 2-3 4M6.6 6.6C3.9 8.4 2 12 2 12s3.5 7 10 7c1.6 0 3-.4 4.3-1"/>'),
    lock: svg('<rect x="5" y="11" width="14" height="10" rx="2"/><path d="M8 11V7a4 4 0 018 0v4"/>'),
    unlock: svg('<rect x="5" y="11" width="14" height="10" rx="2"/><path d="M8 11V7a4 4 0 017.5-2"/>'),
  };
})();
