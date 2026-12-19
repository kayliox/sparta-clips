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
  E.isVisual = (it) => { const k = E.kind(it); return k === "video" || k === "image" || k === "text" || k === "shape" || k === "region"; };
  /** A freeze frame: a clip item that stands still on its in-point (no sound). */
  E.isHold = (it) => !!(it && it.hold === true && E.kind(it) === "video");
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
        return clampSpeed(pts[i - 1].v + (pts[i].v - pts[i - 1].v) * E.ease(pts[i - 1].ease || "linear", f));
      }
      return clampSpeed(pts[pts.length - 1].v);
    }
    return clampSpeed(it.speed == null ? 1 : it.speed);
  };
  const clampSpeed = (v) => Math.max(0.05, Math.min(8, +v || 1));
  // source seconds consumed from the item start to local time t (cached integral for ramps)
  const _rampCache = new WeakMap();
  E.srcOffset = (it, t) => {
    if (t <= 0 || E.isHold(it)) return 0;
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
      const a = arr[i - 1], b = arr[i], span = b.t - a.t, f = E.ease(a.ease || "linear", span > 0 ? (lt - a.t) / span : 1);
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
    if ((k !== "video" && k !== "audio") || E.isHold(it) || !(+it.srcDur > 0)) return Infinity;
    const left = it.srcDur - (+it.in || 0);
    if (!(it.ramp && it.ramp.length)) return left / E.speedAt(it, 0);
    let t = 0, used = 0; const h = 1 / 120;
    while (used < left && t < 36000) { used += E.speedAt(it, t + h / 2) * h; t += h; }
    return t;
  };
  /** The item A that B's transition crosses from (same track, ends inside B's transition). */
  E.transFrom = (b) => {
    if (!b.trans || !(b.trans.dur > 0) || E.kind(b) === "region") return null;
    let best = null, bestD = Infinity;
    const target = b.start + b.trans.dur;
    for (const o of E.items()) {
      if (o === b || o.track !== b.track || !E.isVisual(o) || E.kind(o) === "region") continue;
      if (o.start >= b.start || E.end(o) <= b.start || E.end(o) > target + 2 / E.fps()) continue;
      const d = Math.abs(E.end(o) - target);
      if (d < bestD) { best = o; bestD = d; }
    }
    return best;
  };

  // ── effects pack (mirror of Services/Editor/EditorEffects.cs, line for line) ──
  const FX = E.fx = {};
  const c01 = (v) => Math.max(0, Math.min(1, v));
  const num = (v, d) => { const n = +v; return v == null || v === "" || !isFinite(n) ? d : n; };
  FX.ease = (e, u) => {
    u = c01(u);
    switch (String(e || "").toLowerCase()) {
      case "in": return u * u * u;
      case "out": { const v = 1 - u; return 1 - v * v * v; }
      case "inout": if (u < 0.5) return 4 * u * u * u; { const v = -2 * u + 2; return 1 - v * v * v / 2; }
      default: return u;
    }
  };
  FX.backOut = (u) => { const x = u - 1; return 1 + 2.70158 * x * x * x + 1.70158 * x * x; };
  FX.bounceOut = (u) => {
    u = c01(u); const n1 = 7.5625, d1 = 2.75;
    if (u < 1 / d1) return n1 * u * u;
    if (u < 2 / d1) { u -= 1.5 / d1; return n1 * u * u + 0.75; }
    if (u < 2.5 / d1) { u -= 2.25 / d1; return n1 * u * u + 0.9375; }
    u -= 2.625 / d1; return n1 * u * u + 0.984375;
  };
  FX.ANIMS = ["fade", "pop", "scale", "slideleft", "slideright", "slideup", "slidedown", "typewriter", "bounce"];
  const atype = (a) => { const t = String((a && a.type) || "").toLowerCase(); return FX.ANIMS.includes(t) ? t : ""; };
  FX.animDurs = (anim, d) => {
    let din = anim && anim.in && atype(anim.in) ? Math.max(0.05, num(anim.in.dur, 0.5)) : 0;
    let dout = anim && anim.out && atype(anim.out) ? Math.max(0.05, num(anim.out.dur, 0.5)) : 0;
    if (din + dout > d && din + dout > 0) { const k = d / (din + dout); din *= k; dout *= k; }
    return { din, dout };
  };
  function applyAnim(st, a, u) {
    u = c01(u);
    const e = FX.ease(a.ease || "out", u);
    switch (atype(a)) {
      case "fade": st.alpha *= e; break;
      case "scale": st.s *= Math.max(0.001, e); st.alpha *= Math.min(1, e * 4); break;
      case "pop": st.s *= Math.max(0.001, 0.5 + 0.5 * FX.backOut(e)); st.alpha *= Math.min(1, e * 3); break;
      case "slideleft": st.dx += (1 - e) * 0.3; st.alpha *= e; break;
      case "slideright": st.dx -= (1 - e) * 0.3; st.alpha *= e; break;
      case "slideup": st.dy += (1 - e) * 0.3; st.alpha *= e; break;
      case "slidedown": st.dy -= (1 - e) * 0.3; st.alpha *= e; break;
      case "bounce": st.dy -= (1 - FX.bounceOut(u)) * 0.4; st.alpha *= Math.min(1, u * 5); break;
      case "typewriter": st.reveal = Math.min(st.reveal, e); break;
    }
  }
  /** Animation state at item-local lt of an item lasting d: {s, dx, dy, alpha, reveal}. */
  FX.anim = (anim, lt, d) => {
    const st = { s: 1, dx: 0, dy: 0, alpha: 1, reveal: 1 };
    if (!anim) return st;
    const { din, dout } = FX.animDurs(anim, d);
    if (din > 0 && lt < din) applyAnim(st, anim.in, lt / din);
    if (dout > 0 && lt > d - dout) applyAnim(st, anim.out, (d - lt) / dout);
    return st;
  };
  FX.animMoves = (anim) => !!anim && [anim.in, anim.out].some(a => a && atype(a) && atype(a) !== "typewriter");
  FX.hasTypewriter = (anim) => !!anim && [anim.in, anim.out].some(a => a && atype(a) === "typewriter");
  FX.animBox = (b, s) => { const cx = b.x + b.w / 2, cy = b.y + b.h / 2, w = b.w * s.s, h = b.h * s.s; return { x: cx - w / 2 + s.dx, y: cy - h / 2 + s.dy, w, h }; };

  const N1 = (x) => 0.5 * Math.sin(2 * Math.PI * 1.00 * x + 1.3) + 0.3 * Math.sin(2 * Math.PI * 2.31 * x + 0.7) + 0.2 * Math.sin(2 * Math.PI * 4.13 * x + 2.1);
  const N2 = (x) => 0.5 * Math.sin(2 * Math.PI * 1.13 * x + 0.4) + 0.3 * Math.sin(2 * Math.PI * 2.07 * x + 2.6) + 0.2 * Math.sin(2 * Math.PI * 3.89 * x + 1.1);
  FX.FX_TYPES = ["shake", "punch", "flash"];
  /** Crop after shake / zoom punch at item-local lt. */
  FX.cameraCrop = (fx, lt, c) => {
    if (!fx || !fx.length) return c;
    let z = 1, ox = 0, oy = 0;
    for (const f of fx) {
      const type = String(f.type || "").toLowerCase();
      const t0 = num(f.t, 0), dur = Math.max(0.05, num(f.dur, type === "punch" ? 0.6 : 1)), u = (lt - t0) / dur;
      if (u < 0 || u > 1) continue;
      if (type === "punch") { const k = u < 0.2 ? FX.ease("out", u / 0.2) : 1 - FX.ease("inout", (u - 0.2) / 0.8); z *= 1 + Math.max(0, Math.min(1, num(f.amount, 0.15))) * k; }
      else if (type === "shake") {
        const env = Math.min(1, Math.min(u * 6, (1 - u) * 6));
        const a = 0.04 * Math.max(0, Math.min(1, num(f.amount, 0.5))) * env;
        const sx = (lt - t0) * Math.max(0.5, Math.min(30, num(f.speed, 8)));
        z *= 1 + 2.2 * a; ox += N1(sx) * a; oy += N2(sx) * a;
      }
    }
    if (Math.abs(z - 1) < 1e-12 && ox === 0 && oy === 0) return c;
    const w = c.w / z, h = c.h / z;
    return { x: c.x + (c.w - w) / 2 + ox * c.w, y: c.y + (c.h - h) / 2 + oy * c.h, w, h };
  };
  FX.cameraMoves = (fx) => !!fx && fx.some(f => ["shake", "punch"].includes(String(f.type || "").toLowerCase()));
  /** {a, color}: the flash white-out at lt. */
  FX.flash = (fx, lt) => {
    let a = 0, color = "#ffffff";
    for (const f of fx || []) {
      if (String(f.type || "").toLowerCase() !== "flash") continue;
      const t0 = num(f.t, 0), dur = Math.max(0.05, num(f.dur, 0.35)), u = (lt - t0) / dur;
      if (u < 0 || u > 1) continue;
      let v = u < 0.12 ? u / 0.12 : Math.pow(1 - (u - 0.12) / 0.88, 2);
      v *= Math.max(0, Math.min(1, num(f.amount, 1)));
      if (v > a) { a = v; color = f.color || "#ffffff"; }
    }
    return { a, color };
  };

  FX.LOOKS = { vivid: [0.02, 1.12, 1.4, 0.05, 0], cinematic: [-0.03, 1.18, 0.82, 0.18, 0.35], warm: [0.02, 1.04, 1.08, 0.55, 0.1], cold: [0, 1.06, 0.92, -0.55, 0.1], bw: [0, 1.12, 0, 0, 0.2] };
  /** Colour params of an item ({b, c, s, w, v}) or null when it changes nothing. */
  FX.color = (o) => {
    if (!o || typeof o !== "object") return null;
    const p = { b: Math.max(-1, Math.min(1, num(o.brightness, 0))), c: Math.max(0, Math.min(2, num(o.contrast, 1))), s: Math.max(0, Math.min(2, num(o.saturation, 1))), w: Math.max(-1, Math.min(1, num(o.warmth, 0))), v: Math.max(0, Math.min(1, num(o.vignette, 0))) };
    if (Math.abs(p.b) < 1e-6 && Math.abs(p.c - 1) < 1e-6 && Math.abs(p.s - 1) < 1e-6 && Math.abs(p.w) < 1e-6 && p.v < 1e-6) return null;
    return p;
  };
  FX.channel = (p, ch) => { const gain = ch === 0 ? 1 + 0.18 * p.w : ch === 2 ? 1 - 0.18 * p.w : 1; return { slope: p.c * gain, icept: (0.5 - 0.5 * p.c + 0.35 * p.b) * gain }; };
  FX.satMatrix = (s) => { const lr = 0.2126, lg = 0.7152, lb = 0.0722; return [lr + (1 - lr) * s, lg * (1 - s), lb * (1 - s), lr * (1 - s), lg + (1 - lg) * s, lb * (1 - s), lr * (1 - s), lg * (1 - s), lb + (1 - lb) * s]; };
  FX.smoothStep = (e0, e1, x) => { const t = c01((x - e0) / (e1 - e0)); return t * t * (3 - 2 * t); };
  FX.vignetteAt = (v, d) => 1 - 0.9 * v * FX.smoothStep(0.3, 1.0, d);

  /** The counter value at lt (null = no counter). */
  FX.counterValue = (text, lt, itemStart, markers) => {
    const cn = text && text.counter; if (!cn || cn.on === false) return null;
    if (String(cn.mode || "markers").toLowerCase() === "keys" && cn.keys && cn.keys.length) {
      const keys = cn.keys.map(k => ({ t: num(k.t, 0), v: num(k.v, 0), e: String(k.ease || "linear").toLowerCase() })).map((k, i) => [k, i]).sort((a, b) => (a[0].t - b[0].t) || (a[1] - b[1])).map(x => x[0]);
      if (lt <= keys[0].t) return keys[0].v;
      for (let i = 0; i + 1 < keys.length; i++) {
        const a = keys[i], b = keys[i + 1];
        if (lt >= b.t) continue;
        if (a.e === "hold" || b.t - a.t <= 1e-9) return a.v;
        return a.v + (b.v - a.v) * FX.ease(a.e, (lt - a.t) / (b.t - a.t));
      }
      return keys[keys.length - 1].v;
    }
    const from = num(cn.from, 0), step = num(cn.step, 1);
    let n = 0;
    for (const m of markers || []) { const mt = +m.t; if (isFinite(mt) && mt >= itemStart - 1e-6 && mt <= itemStart + lt + 1e-6) n++; }
    return from + step * n;
  };
  FX.formatNumber = (v, d) => { d = Math.max(0, Math.min(3, d | 0)); const p = Math.pow(10, d); return (Math.floor(v * p + 0.5) / p).toFixed(d); };
  FX.textValue = (text, lt, itemStart, markers) => {
    const value = text && text.value != null ? String(text.value) : "";
    const cv = FX.counterValue(text, lt, itemStart, markers);
    if (cv == null) return value;
    const s = FX.formatNumber(cv, num(text.counter.decimals, 0));
    return value.includes("{n}") ? value.split("{n}").join(s) : (value.length ? value + " " + s : s);
  };
  FX.revealCount = (shown, reveal) => { const total = [...shown].filter(ch => ch !== "\n" && ch !== "\r").length; return reveal >= 1 ? total : Math.max(0, Math.min(total, Math.floor(total * reveal + 1e-6))); };
  /** The text style an item shows at lt (counter value, typewriter reveal); null fields left out so cache keys match C#. */
  FX.textAt = (it, lt) => {
    const t = it.text || {};
    const value = FX.textValue(t, lt, +it.start || 0, (E.P && E.P.markers) || []);
    const st = FX.anim(it.anim, lt, +it.dur || 0);
    const out = Object.assign({}, t, { value });
    delete out.counter;
    if (st.reveal < 1) out.reveal = FX.revealCount(value, st.reveal);
    return out;
  };

  FX.SHAPES = ["rect", "ellipse", "line", "arrow"];
  FX.drawProgress = (shape, lt) => { const dr = shape && shape.draw; if (!dr || dr.on !== true) return 1; return FX.ease("inout", lt / Math.max(0.05, num(dr.dur, 0.6))); };
  FX.quantProgress = (p) => p >= 1 ? 1 : Math.floor(p * 60) / 60;
  const dist = (a, b) => Math.sqrt((b[0] - a[0]) * (b[0] - a[0]) + (b[1] - a[1]) * (b[1] - a[1]));
  FX.cut = (pts, p) => {
    if (p >= 1 || pts.length < 2) return pts;
    if (p <= 0) return [pts[0]];
    let total = 0; for (let i = 1; i < pts.length; i++) total += dist(pts[i - 1], pts[i]);
    const want = total * p; let acc = 0; const r = [pts[0]];
    for (let i = 1; i < pts.length; i++) {
      const d = dist(pts[i - 1], pts[i]);
      if (acc + d >= want) { const f = d > 0 ? (want - acc) / d : 0; r.push([pts[i - 1][0] + (pts[i][0] - pts[i - 1][0]) * f, pts[i - 1][1] + (pts[i][1] - pts[i - 1][1]) * f]); return r; }
      acc += d; r.push(pts[i]);
    }
    return r;
  };
  /** {path, closed, head, width}: the shape in the box's pixels, cut to the draw-on progress p. */
  FX.shape = (shape, bw, bh, unit, p) => {
    const kind = String(shape.kind || "rect").toLowerCase(), stroke = shape.stroke;
    const strokeOn = !stroke || stroke.on !== false;
    const width = strokeOn ? Math.max(0.5, num(stroke && stroke.width, 0.008) * unit) : 0;
    const g = { width, closed: false, head: null, path: [] };
    const ins = width / 2 + 1, pts = [];
    if (kind === "ellipse") {
      const cx = bw / 2, cy = bh / 2, rx = Math.max(1, bw / 2 - ins), ry = Math.max(1, bh / 2 - ins);
      for (let i = 0; i <= 96; i++) { const a = -Math.PI / 2 + 2 * Math.PI * i / 96; pts.push([cx + rx * Math.cos(a), cy + ry * Math.sin(a)]); }
      g.closed = true;
    } else if (kind === "line" || kind === "arrow") {
      const ln = shape.line || {};
      pts.push([num(ln.x1, 0.05) * bw, num(ln.y1, 0.5) * bh]); pts.push([num(ln.x2, 0.95) * bw, num(ln.y2, 0.5) * bh]);
    } else {
      const x0 = ins, y0 = ins, x1 = bw - ins, y1 = bh - ins;
      const r = Math.max(0, Math.min(0.5, num(shape.radius, 0))) * Math.min(x1 - x0, y1 - y0);
      const arc = (cx, cy, a0) => { for (let i = 0; i <= 8; i++) { const a = a0 + Math.PI / 2 * i / 8; pts.push([cx + r * Math.cos(a), cy + r * Math.sin(a)]); } };
      if (r < 0.5) pts.push([x0, y0], [x1, y0], [x1, y1], [x0, y1], [x0, y0]);
      else { arc(x0 + r, y0 + r, Math.PI); arc(x1 - r, y0 + r, -Math.PI / 2); arc(x1 - r, y1 - r, 0); arc(x0 + r, y1 - r, Math.PI / 2); pts.push(pts[0]); }
      g.closed = true;
    }
    g.path = FX.cut(pts, p);
    if (kind === "arrow" && pts.length === 2) {
      const hs = Math.max(0, Math.min(1, (p - 0.85) / 0.15));
      if (hs > 0) {
        const [ax, ay] = pts[0], [bx, by] = pts[1];
        const len = Math.max(1e-6, Math.sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay)));
        const ux = (bx - ax) / len, uy = (by - ay) / len;
        const hl = Math.max(3 * width, num(shape.head, 0.035) * unit) * hs, ang = 28 * Math.PI / 180, c = Math.cos(ang), s = Math.sin(ang);
        g.head = [[bx - hl * (ux * c - uy * s), by - hl * (uy * c + ux * s)], [bx, by], [bx - hl * (ux * c + uy * s), by - hl * (uy * c - ux * s)]];
      }
    }
    return g;
  };
  FX.rnd = (a, b) => { const v = Math.sin(a * 12.9898 + b * 78.233) * 43758.5453; return 2 * (v - Math.floor(v)) - 1; };
  FX.GLITCH_SLICES = 14; FX.GLITCH_STEPS = 12;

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
