// Sparta Clips editor — core: the project model mirror, ops round-trip to C# (EditorProjectStore owns the truth and the
// ONE undo stack shared with the control API), time/keyframe/speed maths shared by the preview, timeline and inspector.
// Classic script (zero-build); the editor modules share window.SCEd.
(function () {
  "use strict";
  const E = window.SCEd = window.SCEd || {};
  const bridge = () => (window.chrome && chrome.webview && chrome.webview.hostObjects) ? chrome.webview.hostObjects.clipsBridge : null;
  E.bridge = bridge;
  E.native = !!bridge();
  // Calls into C#. Returns the parsed JSON (or the raw value), null when there is no bridge / the call failed.
  E.call = async (name, ...args) => {
    const b = bridge(); if (!b) return null;
    try { const r = await b[name](...args); if (typeof r === "string" && (r[0] === "{" || r[0] === "[")) { try { return JSON.parse(r); } catch { return r; } } return r; }
    catch (e) { console.warn("bridge " + name + " failed", e); return null; }
  };

  // ── state ──
  E.P = null;                // the project (as broadcast by C#)
  E.rev = 0;
  E.hist = { canUndo: false, canRedo: false, undoLabel: "", redoLabel: "" };
  E.sel = new Set();         // selected item ids
  E.selMarker = null;
  E.t = 0;                   // playhead (seconds)
  E.variant = "main";        // preview / layout editing target: "main" | "phone"
  E.listeners = [];          // (payload) => void, after every project change
  E.on = (fn) => E.listeners.push(fn);
  const emit = (p) => { for (const fn of E.listeners) { try { fn(p); } catch (e) { console.error(e); } } };

  // Browser preview (no bridge): a local store with the same ops, so the UI can be tried in a plain browser.
  const local = { undo: [], redo: [] };

  E.setProject = (payload) => {
    if (!payload || !payload.project) return;
    if (!payload.reset && payload.rev && payload.rev < E.rev) return;   // an older broadcast after a newer apply
    const prevId = E.P && E.P.id;
    E.P = payload.project; E.rev = payload.rev || E.rev;
    E.hist = { canUndo: !!payload.canUndo, canRedo: !!payload.canRedo, undoLabel: payload.undoLabel || "", redoLabel: payload.redoLabel || "" };
    if (prevId !== E.P.id || payload.reset) { E.sel.clear(); E.selMarker = null; }
    // drop selections of items that no longer exist
    for (const id of [...E.sel]) if (!E.item(id)) E.sel.delete(id);
    E.indexItems();
    emit(payload);
  };
  window.onEditorOps = (payload) => { try { E.setProject(payload); } catch (e) { console.error(e); } };

  /** Apply ops (one undo step). Resolves to the C# result ({ok, error, created, changed}). */
  E.apply = async (ops, label, merge) => {
    if (!Array.isArray(ops)) ops = [ops];
    if (!E.native) return E.localApply(ops, label);
    const r = await E.call("EditorApply", JSON.stringify(ops), label || "", merge || "");
    if (!r || !r.ok) { if (r && r.error) window.SC && SC.showToast("Can't do that", r.error); return r || { ok: false }; }
    return r;
  };
  E.undo = async () => { if (!E.native) return E.localStep(local.undo, local.redo); const r = await E.call("EditorUndo"); if (r && !r.ok && r.error) SC.showToast("Undo", r.error); };
  E.redo = async () => { if (!E.native) return E.localStep(local.redo, local.undo); const r = await E.call("EditorRedo"); if (r && !r.ok && r.error) SC.showToast("Redo", r.error); };

  // ── lookups ──
  let _items = new Map(), _tracks = new Map();
  E.indexItems = () => {
    _items = new Map(); _tracks = new Map();
    if (!E.P) return;
    for (const t of E.P.tracks || []) {
      _tracks.set(t.id, t);
      if (t.kind === "captions") for (const c of t.items || []) { c.__cap = t.id; _items.set(c.id, c); }
    }
    (E.P.items || []).forEach((it, i) => { it.__i = i; _items.set(it.id, it); });
  };
  E.item = (id) => _items.get(id) || null;
  E.track = (id) => _tracks.get(id) || null;
  E.items = () => (E.P && E.P.items) || [];
  E.tracks = () => (E.P && E.P.tracks) || [];
  E.isCaption = (it) => !!(it && it.__cap);
  E.kind = (it) => it.__cap ? "caption" : (it.type || "video");
  E.isVisual = (it) => { const k = E.kind(it); return k === "video" || k === "image" || k === "text"; };
  E.end = (it) => (+it.start || 0) + (+it.dur || 0);
  E.duration = () => { let e = 0; if (!E.P) return 0; for (const it of _items.values()) e = Math.max(e, E.end(it)); return e; };
  E.fps = () => (E.P && +E.P.canvas.fps) || 60;
  E.frame = () => 1 / E.fps();
  E.snapFrame = (t) => Math.round(t * E.fps()) / E.fps();
  E.canvasSize = (variant) => {
    const v = variant || E.variant;
    if (!E.P) return { w: 1920, h: 1080 };
    if (v === "phone") {
      const pv = ((E.P.output && E.P.output.variants) || []).find(x => x.name === "phone");
      return { w: (pv && pv.canvas && +pv.canvas.w) || 1080, h: (pv && pv.canvas && +pv.canvas.h) || 1920 };
    }
    return { w: +E.P.canvas.w || 1920, h: +E.P.canvas.h || 1080 };
  };
  E.hasPhone = () => !!(E.P && ((E.P.output && E.P.output.variants) || []).some(v => v.name === "phone"));

  // ── maths (mirror of EditorOps.cs) ──
  E.ease = (e, f) => {
    f = Math.max(0, Math.min(1, f));
    switch (e) {
      case "in": return f * f * f;
      case "out": return 1 - Math.pow(1 - f, 3);
      case "inout": return f < 0.5 ? 4 * f * f * f : 1 - Math.pow(-2 * f + 2, 3) / 2;
      case "hold": return f >= 1 ? 1 : 0;
      default: return f;
    }
  };
  E.speedAt = (it, t) => {
    const ramp = it.ramp;
    if (ramp && ramp.length) {
      const pts = ramp.slice().sort((a, b) => a.t - b.t);
      if (t <= pts[0].t) return clampSpeed(pts[0].v);
      for (let i = 1; i < pts.length; i++) if (t <= pts[i].t) {
        const span = pts[i].t - pts[i - 1].t, f = span > 0 ? (t - pts[i - 1].t) / span : 1;
        return clampSpeed(pts[i - 1].v + (pts[i].v - pts[i - 1].v) * E.ease(pts[i].ease || "linear", f));
      }
      return clampSpeed(pts[pts.length - 1].v);
    }
    return clampSpeed(it.speed == null ? 1 : it.speed);
  };
  const clampSpeed = (v) => Math.max(0.05, Math.min(8, +v || 1));
  // source seconds consumed from the item start to local time t (cached integral for ramps)
  const _rampCache = new WeakMap();
  E.srcOffset = (it, t) => {
    if (t <= 0) return 0;
    if (!(it.ramp && it.ramp.length)) return t * E.speedAt(it, 0);
    let c = _rampCache.get(it);
    const step = 1 / 240;
    if (!c || c.dur !== it.dur || c.key !== JSON.stringify(it.ramp)) {
      const n = Math.ceil(Math.max(it.dur || 0, t) / step) + 2, cum = new Float64Array(n + 1);
      for (let i = 0; i < n; i++) cum[i + 1] = cum[i] + E.speedAt(it, (i + 0.5) * step) * step;
      c = { dur: it.dur, key: JSON.stringify(it.ramp), cum }; _rampCache.set(it, c);
    }
    const x = t / step, i = Math.min(Math.floor(x), c.cum.length - 2), f = x - i;
    return c.cum[i] + (c.cum[i + 1] - c.cum[i]) * f;
  };
  /** Source time (seconds into the file) shown at timeline time T. */
  E.srcTime = (it, T) => (+it.in || 0) + E.srcOffset(it, T - it.start);

  const lerp = (a, b, f) => a + (b - a) * f;
  /** A keyframed property at item-local time lt: rect props → {x,y,w,h}, opacity → number. */
  E.kfAt = (it, prop, lt, base) => {
    const arr = it.kf && it.kf[prop];
    if (!arr || !arr.length) return base;
    if (lt <= arr[0].t) return pick(arr[0], prop);
    for (let i = 1; i < arr.length; i++) if (lt <= arr[i].t) {
      const a = arr[i - 1], b = arr[i], span = b.t - a.t, f = E.ease(b.ease || "linear", span > 0 ? (lt - a.t) / span : 1);
      if (prop === "opacity") return lerp(+a.v, +b.v, f);
      return { x: lerp(a.x, b.x, f), y: lerp(a.y, b.y, f), w: lerp(a.w, b.w, f), h: lerp(a.h, b.h, f) };
    }
    return pick(arr[arr.length - 1], prop);
  };
  const pick = (k, prop) => prop === "opacity" ? +k.v : { x: +k.x, y: +k.y, w: +k.w, h: +k.h };
  const FULL = { x: 0, y: 0, w: 1, h: 1 };
  /** Geometry of a visual item for a variant at item-local time lt: {box, crop, fit, opacity, hidden}. */
  E.geom = (it, lt, variant) => {
    const v = variant || E.variant;
    const ov = it.variants && it.variants[v];
    let box = it.box || FULL, crop = it.crop || FULL, fit = it.fit || "contain";
    if (ov && ov.box) box = ov.box; else box = E.kfAt(it, "box", lt, box);
    if (ov && ov.crop) crop = ov.crop; else crop = E.kfAt(it, "crop", lt, crop);
    if (ov && ov.fit) fit = ov.fit;
    let opacity = E.kfAt(it, "opacity", lt, it.opacity == null ? 1 : +it.opacity);
    const hidden = !!(ov && ov.hidden);
    // phone version: full-frame pictures without their own phone crop cover the 9:16 frame (or sit on a blurred copy)
    let auto = "";
    // A phone crop the user panned/zoomed (full box + cover) stays in pan mode, so it can be moved again;
    // before, the first pan turned it into a normal box and the next drag moved the box itself (black bars).
    const panned = v === "phone" && ov && ov.crop && ov.fit === "cover" && isFull(ov.box);
    if (v === "phone" && (panned || !(ov && (ov.box || ov.crop))) && (it.type === "video" || it.type === "image") && isFull(box)) {
      auto = panned ? "cover" : ((E.P.output && E.P.output.phone && E.P.output.phone.mode) || "crop") === "blur" ? "blur" : "cover";
      fit = auto === "blur" ? "contain" : "cover";
    }
    return { box, crop, fit, opacity, hidden, auto };
  };
  const isFull = (b) => !b || (Math.abs(b.x) < 0.01 && Math.abs(b.y) < 0.01 && Math.abs(b.w - 1) < 0.01 && Math.abs(b.h - 1) < 0.01);
  E.isFull = isFull;
  /** Picture alpha from fades at local time lt. */
  E.fadeAlpha = (it, lt) => {
    let a = 1; const d = +it.dur || 0;
    if (it.fadeIn > 0 && lt < it.fadeIn) a *= Math.max(0, lt / it.fadeIn);
    if (it.fadeOut > 0 && lt > d - it.fadeOut) a *= Math.max(0, (d - lt) / it.fadeOut);
    return a;
  };
  /** Max timeline length from the current in-point (source bound). */
  E.maxDur = (it) => {
    const k = E.kind(it);
    if ((k !== "video" && k !== "audio") || !(+it.srcDur > 0)) return Infinity;
    const left = it.srcDur - (+it.in || 0);
    if (!(it.ramp && it.ramp.length)) return left / E.speedAt(it, 0);
    let t = 0, used = 0; const h = 1 / 120;
    while (used < left && t < 36000) { used += E.speedAt(it, t + h / 2) * h; t += h; }
    return t;
  };
  /** The item A that B's transition crosses from (same track, ends inside B's transition). */
  E.transFrom = (b) => {
    if (!b.trans || !(b.trans.dur > 0)) return null;
    let best = null, bestD = Infinity;
    const target = b.start + b.trans.dur;
    for (const o of E.items()) {
      if (o === b || o.track !== b.track || !E.isVisual(o)) continue;
      if (o.start >= b.start || E.end(o) <= b.start || E.end(o) > target + 2 / E.fps()) continue;
      const d = Math.abs(E.end(o) - target);
      if (d < bestD) { best = o; bestD = d; }
    }
    return best;
  };

  // ── track order ──
  // Video track z-order = array order (first = bottom). The timeline shows captions on top, then video tracks top
  // (highest) to bottom, then audio tracks.
  E.rows = () => {
    const tr = E.tracks();
    const cap = tr.filter(t => t.kind === "captions"), vid = tr.filter(t => (t.kind || "video") === "video").reverse(), aud = tr.filter(t => t.kind === "audio");
    return cap.concat(vid, aud);
  };
  E.anySolo = () => E.tracks().some(t => t.solo);
  E.trackAudible = (t) => t && !t.muted && (!E.anySolo() || t.solo);

  // ── formatting ──
  E.fmt = (t, frames) => {
    t = Math.max(0, t || 0);
    const fps = E.fps(), m = Math.floor(t / 60), s = Math.floor(t % 60);
    let out = m + ":" + String(s).padStart(2, "0");
    if (frames) out += "." + String(Math.floor((t - Math.floor(t)) * fps + 1e-6)).padStart(fps > 99 ? 3 : 2, "0");
    return out;
  };
  E.fmtFine = (t) => { t = Math.max(0, t || 0); const m = Math.floor(t / 60), s = (t % 60); return m + ":" + s.toFixed(2).padStart(5, "0"); };
  E.uid = () => Math.random().toString(36).slice(2, 8);

  // ── local (browser preview) store: same ops, minimal, so the page runs without the app ──
  E.localApply = (ops, label) => {
    const before = JSON.stringify(E.P);
    const created = [];
    try { for (const op of ops) localOp(op, created); }
    catch (e) { E.P = JSON.parse(before); E.indexItems(); window.SC && SC.showToast("Can't do that", String(e.message || e)); return { ok: false, error: String(e) }; }
    local.undo.push(before); local.redo = [];
    E.setProject({ project: E.P, rev: E.rev + 1, canUndo: true, canRedo: false, source: "ui", label });
    return { ok: true, created };
  };
  E.localStep = (from, to) => {
    if (!from.length) return;
    to.push(JSON.stringify(E.P));
    E.setProject({ project: JSON.parse(from.pop()), rev: E.rev + 1, canUndo: local.undo.length > 0, canRedo: local.redo.length > 0, source: "ui" });
  };
  function localOp(op, created) {
    const P = E.P, find = (id) => { const it = (P.items || []).find(i => i.id === id); if (!it) throw new Error("no item " + id); return it; };
    const id = () => "i" + E.uid();
    switch (op.op) {
      case "add_item": { const it = Object.assign({ id: id(), start: 0, dur: 5, box: { ...FULL }, crop: { ...FULL }, fit: "contain", opacity: 1 }, op.item); if (!it.id) it.id = id(); P.items.push(it); created.push(it.id); break; }
      case "update_item": { const it = find(op.id); for (const k in op.set) { if (op.set[k] === null) delete it[k]; else it[k] = op.set[k]; } break; }
      case "move_item": { const it = find(op.id); if (op.start != null) it.start = Math.max(0, op.start); if (op.track) it.track = op.track; break; }
      case "trim_item": { const it = find(op.id); if (op.edge === "start") { const d = op.t - it.start; it.start += d; it.dur -= d; if (it.in != null) it.in += d * E.speedAt(it, 0); } else it.dur = Math.max(0.05, op.t - it.start); break; }
      case "split_item": { const it = find(op.id); const lt = op.t - it.start; const r = JSON.parse(JSON.stringify(it)); r.id = id(); r.start = op.t; r.dur = it.dur - lt; if (r.in != null) r.in += E.srcOffset(it, lt); delete r.trans; it.dur = lt; P.items.push(r); created.push(r.id); break; }
      case "delete_items": for (const i of op.ids) P.items.splice(P.items.indexOf(find(i)), 1); break;
      case "set_canvas": { const pr = { "21:9": [3440, 1440], "16:9": [1920, 1080], "4:3": [1440, 1080], "9:16": [1080, 1920], "1:1": [1080, 1080] }[op.preset || (op.set && op.set.preset)]; if (pr) { P.canvas.w = pr[0]; P.canvas.h = pr[1]; P.canvas.preset = op.preset || op.set.preset; } break; }
      case "add_marker": P.markers.push({ id: "k" + E.uid(), t: op.t, label: op.label || "", color: op.color || "#ffb030" }); break;
      default: break;   // other ops need the app
    }
  }
  E.demoProject = () => ({
    version: 2, id: "demo", name: "Browser preview", canvas: { w: 3440, h: 1440, fps: 60, bg: "#000000", preset: "21:9" },
    tracks: [{ id: "v1", kind: "video", name: "Video 1" }, { id: "v2", kind: "video", name: "Video 2" }, { id: "a1", kind: "audio", name: "Music" }],
    items: [], markers: [], output: { loudness: { on: true, lufs: -14 }, variants: [], phone: { mode: "crop" } },
  });
})();
