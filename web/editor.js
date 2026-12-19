// Sparta Clips editor — the view: top bar, media bin, preview stage (with move / resize / crop handles, guides and the
// phone version), inspector, timeline host, export / queue / share, keyboard shortcuts and the control-API link.
// Depends on editor-core.js (model), editor-preview.js (compositor + sound), editor-timeline.js (timeline).
(function () {
  "use strict";
  const E = window.SCEd, pv = E.pv, tl = E.tl;
  const SC = window.SC;
  const $ = (s, r) => (r || document).querySelector(s), $$ = (s, r) => [...(r || document).querySelectorAll(s)];
  const esc = E.esc = SC ? SC.esc : (s) => String(s == null ? "" : s).replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
  const ICO = E.ICO;
  const TRANSITIONS = ["fade", "dissolve", "fadeblack", "fadewhite", "wipeleft", "wiperight", "wipeup", "wipedown", "slideleft", "slideright", "slideup", "slidedown", "circleopen", "circleclose", "zoomin", "flash", "glitch", "whippan"];
  const TRANS_LABEL = { fade: "Cross fade", dissolve: "Dissolve", fadeblack: "Dip to black", fadewhite: "Dip to white", wipeleft: "Wipe left", wiperight: "Wipe right", wipeup: "Wipe up", wipedown: "Wipe down", slideleft: "Slide left", slideright: "Slide right", slideup: "Slide up", slidedown: "Slide down", circleopen: "Circle open", circleclose: "Circle close", zoomin: "Zoom in", flash: "Flash", glitch: "Glitch", whippan: "Whip pan" };
  // effects pack (docs/EDITOR_PROJECT.md "Effects")
  const ANIM_LABEL = { fade: "Fade", pop: "Pop", scale: "Scale", slideleft: "Slide left", slideright: "Slide right", slideup: "Slide up", slidedown: "Slide down", bounce: "Bounce", typewriter: "Typewriter" };
  const ANIM_EASES = [["out", "Ease out"], ["inout", "Smooth"], ["in", "Ease in"], ["linear", "Linear"]];
  const LOOK_LABEL = { vivid: "Vivid", cinematic: "Cinematic", warm: "Warm", cold: "Cold", bw: "Black and white" };
  const FX_LABEL = { shake: "Shake", punch: "Zoom punch", flash: "Flash" };
  const SHAPE_LABEL = { rect: "Box", ellipse: "Circle", line: "Line", arrow: "Arrow" };
  const PRESETS = ["21:9", "16:9", "4:3", "9:16", "1:1"];
  const LAYOUTS = [["full", "Full"], ["center", "Center"], ["left", "Left half"], ["right", "Right half"], ["top", "Top half"], ["bottom", "Bottom half"], ["pip-tl", "PiP top left"], ["pip-tr", "PiP top right"], ["pip-bl", "PiP bottom left"], ["pip-br", "PiP bottom right"]];
  const EASES = [["inout", "Smooth"], ["linear", "Linear"], ["in", "Ease in"], ["out", "Ease out"], ["hold", "Hold"]];
  const FONTS = ["Segoe UI", "Arial", "Impact", "Bahnschrift", "Consolas", "Georgia", "Trebuchet MS", "Verdana", "Comic Sans MS", "Segoe UI Black"];
  let mounted = false, visible = false;
  // panel sizes: defaults, limits (px). The preview between them never gets narrower than PREVIEW_MIN.
  const PANEL = { bin: { def: 260, min: 180, max: 520 }, insp: { def: 320, min: 260, max: 560 }, tl: { def: 300, min: 150 } };
  const PREVIEW_MIN = 420;
  const ui = { binTab: "clips", search: "", tlH: PANEL.tl.def, binW: PANEL.bin.def, inspW: PANEL.insp.def, crop: false, kfEase: "inout", proxy: true, vol: 1, cropAspect: "free", grid: false, capSrc: "auto" };
  try { Object.assign(ui, JSON.parse(localStorage.getItem("scEditorUi") || "{}")); } catch {}
  ui.binW = clampN(+ui.binW || PANEL.bin.def, PANEL.bin.min, PANEL.bin.max);
  ui.inspW = clampN(+ui.inspW || PANEL.insp.def, PANEL.insp.min, PANEL.insp.max);
  ui.tlH = Math.max(PANEL.tl.min, +ui.tlH || PANEL.tl.def);
  const saveUi = () => { try { localStorage.setItem("scEditorUi", JSON.stringify({ binTab: ui.binTab, tlH: ui.tlH, binW: ui.binW, inspW: ui.inspW, kfEase: ui.kfEase, proxy: ui.proxy, vol: ui.vol, grid: ui.grid, capSrc: ui.capSrc })); } catch {} };
  function clampN(v, lo, hi) { return Math.max(lo, Math.min(hi, v)); }
  const ico = (d, size) => `<svg viewBox="0 0 24 24" width="${size || 16}" height="${size || 16}" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${d}</svg>`;
  const STATUS_ICO = {
    saved: ico('<path d="M5 12.5l4.5 4.5L19 7.5"/>', 14),
    saving: ico('<path d="M12 3a9 9 0 109 9"/>', 14),
    unsaved: ico('<circle cx="12" cy="12" r="4" fill="currentColor" stroke="none"/>', 14),
  };

  // ── quick tools (top bar) ──
  // Every tool also lives elsewhere (keys, inspector, bin, timeline), so a collapsed group loses nothing.
  // Groups collapse into "More" in TOOL_COLLAPSE order as the bar narrows.
  const TOOL_GROUPS = [
    { id: "edit", label: "Edit", tools: [
      { id: "select", label: "Select", key: "V", icon: '<path d="M6 3l13 8-6 1.6L10.4 19z"/>', toggle: true, active: () => tl.tool !== "razor", act: () => tl.setTool("select") },
      { id: "razor", label: "Razor", key: "C", icon: '<circle cx="6" cy="6" r="3"/><circle cx="6" cy="18" r="3"/><path d="M20 4L8.1 15.9M14.5 14.5L20 20M8.1 8.1L12 12"/>', toggle: true, active: () => tl.tool === "razor", act: () => tl.setTool("razor") },
      { id: "split", label: "Split at the playhead", key: "S", icon: '<path d="M12 3v18"/><path d="M4 8h5v8H4zM15 8h5v8h-5z"/>', enabled: () => splitTargets().length > 0, act: () => splitAtPlayhead() },
      { id: "delete", label: "Delete", key: "Delete", icon: '<path d="M4 7h16M10 11v6M14 11v6M6 7l1 13h10l1-13M9 7V4h6v3"/>', enabled: () => E.sel.size > 0, act: () => deleteSel() },
      { id: "duplicate", label: "Duplicate", key: "Ctrl+D", icon: '<rect x="8" y="8" width="12" height="12" rx="2"/><path d="M16 8V5a1 1 0 00-1-1H5a1 1 0 00-1 1v10a1 1 0 001 1h3"/>', enabled: () => E.sel.size > 0, act: () => duplicateSel() },
      { id: "ripple", label: "Ripple delete (close the gap)", key: "Shift+Delete", icon: '<path d="M3 7h6M15 7h6M9 4l3 3-3 3M15 4l-3 3 3 3"/><path d="M5 14h14v6H5z"/>', enabled: () => E.sel.size > 0, act: () => rippleDelete() },
    ] },
    { id: "add", label: "Add", tools: [
      { id: "text", label: "Add text", key: "T", icon: '<path d="M5 6V4h14v2M12 4v16M9 20h6"/>', act: () => E.addText() },
      { id: "effects", label: "Effects: lower third, counter, shapes, blur, freeze, shake, looks", icon: '<path d="M12 3l1.8 4.7L18.5 9.5l-4.7 1.8L12 16l-1.8-4.7L5.5 9.5l4.7-1.8z"/><path d="M18.5 15l.8 2.2 2.2.8-2.2.8-.8 2.2-.8-2.2-2.2-.8 2.2-.8z"/>', act: () => {
        const b = $('.ed-tool[data-tool-id="effects"]'), r = b && b.offsetParent ? b.getBoundingClientRect() : null;
        E.effectsMenu(r ? r.left : innerWidth / 2 - 100, r ? r.bottom + 4 : 120);
      } },
      { id: "photo", label: "Add photo", icon: '<rect x="3" y="4" width="18" height="16" rx="2"/><circle cx="9" cy="10" r="2"/><path d="M21 16l-5-5-9 9"/>', act: () => pickMedia("image") },
      { id: "music", label: "Add music", icon: '<path d="M9 18V5l11-2v13"/><circle cx="6" cy="18" r="3"/><circle cx="17" cy="16" r="3"/>', act: () => pickMedia("audio") },
      { id: "marker", label: "Marker at the playhead", key: "M", icon: '<path d="M6 3h12v13l-6 5-6-5z"/>', act: () => addMarker() },
      { id: "transition", label: "Cross fade into the selected item", icon: '<path d="M4 5h7v14H4zM13 5h7v14h-7z" opacity=".55"/><path d="M8 12h8M14 9l3 3-3 3"/>', enabled: () => !!transitionTarget(), act: () => addTransition() },
    ] },
    { id: "timeline", label: "Timeline", tools: [
      { id: "snap", label: "Snapping", key: "N", icon: '<path d="M6 3v8a6 6 0 0012 0V3"/><path d="M6 7h4M14 7h4"/>', toggle: true, active: () => !!tl.snap, act: () => tl.setSnap(!tl.snap) },
      { id: "zoomOut", label: "Zoom out", key: "Ctrl+−", icon: '<circle cx="11" cy="11" r="7"/><path d="M8 11h6M20 20l-4-4"/>', act: () => tl.zoomBy(1 / 1.5) },
      { id: "zoomFit", label: "Zoom to fit", key: "Shift+Z", icon: '<path d="M4 9V4h5M20 9V4h-5M4 15v5h5M20 15v5h-5"/>', act: () => tl.fit(true) },
      { id: "zoomIn", label: "Zoom in", key: "Ctrl+=", icon: '<circle cx="11" cy="11" r="7"/><path d="M8 11h6M11 8v6M20 20l-4-4"/>', act: () => tl.zoomBy(1.5) },
    ] },
    { id: "preview", label: "Preview", tools: [
      { id: "phone", label: "Phone preview", key: "P", icon: '<rect x="7" y="2" width="10" height="20" rx="2"/><path d="M11 18h2"/>', toggle: true, active: () => E.variant === "phone", act: () => setVariant(E.variant === "phone" ? "main" : "phone") },
      { id: "grid", label: "Safe area and grid", key: "G", icon: '<rect x="3" y="4" width="18" height="16" rx="2"/><path d="M9 4v16M15 4v16M3 10h18M3 14h18" opacity=".6"/>', toggle: true, active: () => !!ui.grid, act: () => toggleGrid() },
    ] },
    { id: "extra", label: "Sound and captions", tools: [
      { id: "captions", label: "Generate captions", icon: '<rect x="3" y="5" width="18" height="14" rx="3"/><path d="M10 10.5a2 2 0 100 3M17 10.5a2 2 0 100 3"/>', enabled: () => !capBusy() && E.items().some(i => E.kind(i) === "video"), act: () => E.generateCaptions(capItem(), ui.capSrc) },
      { id: "loudness", label: "Level the loudness", icon: '<path d="M4 15v-6M8 18V6M12 15V9M16 20V4M20 15v-6"/>', toggle: true, active: () => !!(E.P && E.P.output.loudness && E.P.output.loudness.on !== false), act: () => toggleLoudness() },
    ] },
  ];
  const TOOLS = TOOL_GROUPS.flatMap(g => g.tools.map(t => Object.assign({ group: g.id }, t)));
  const TOOL_COLLAPSE = ["extra", "preview", "timeline", "add", "canvas", "lbl:queue", "lbl:share", "edit"];
  function toolBtn(t) {
    const tip = t.label + (t.key ? "  (" + t.key + ")" : "");
    return `<button class="ed-tool" data-tool-id="${t.id}" title="${esc(tip)}" aria-label="${esc(t.label)}"${t.toggle ? ' aria-pressed="false"' : ""}>${ico(t.icon)}</button>`;
  }

  // ── small UI helpers ──
  E.toast = (title, msg, type) => SC ? SC.showToast(title, msg, type) : console.log(title, msg);
  E.menu = (x, y, items) => {
    closeMenu();
    const m = document.createElement("div"); m.className = "ed-menu"; m.setAttribute("role", "menu");
    m.innerHTML = items.map((it, i) => it === "-" ? `<div class="ed-menu-sep"></div>` : `<button role="menuitem" data-i="${i}"${it[2] ? " disabled" : ""}>${esc(it[0])}</button>`).join("");
    document.body.appendChild(m);
    const r = m.getBoundingClientRect();
    m.style.left = Math.min(x, innerWidth - r.width - 6) + "px"; m.style.top = Math.min(y, innerHeight - r.height - 6) + "px";
    m.addEventListener("click", (e) => { const b = e.target.closest("button"); if (!b) return; closeMenu(); const fn = items[+b.dataset.i][1]; fn && fn(); });
    setTimeout(() => document.addEventListener("pointerdown", outside, true), 0);
    function outside(e) { if (!m.contains(e.target)) closeMenu(); }
    E._menu = { m, outside };
  };
  function closeMenu() { if (E._menu) { E._menu.m.remove(); document.removeEventListener("pointerdown", E._menu.outside, true); E._menu = null; } }
  E.inlineEdit = (el, value, done) => {
    const inp = document.createElement("input"); inp.className = "ed-inline"; inp.value = value || "";
    const r = el.getBoundingClientRect();
    Object.assign(inp.style, { left: r.left + "px", top: (r.top - 2) + "px", width: Math.max(140, r.width + 20) + "px" });
    document.body.appendChild(inp); inp.focus(); inp.select();
    let fin = false;
    const finish = (ok) => { if (fin) return; fin = true; const v = inp.value.trim(); inp.remove(); if (ok && v !== value) done(v); };
    inp.addEventListener("keydown", (e) => { e.stopPropagation(); if (e.key === "Enter") finish(true); else if (e.key === "Escape") finish(false); });
    inp.addEventListener("blur", () => finish(true));
  };
  E.editMarker = (m) => {
    const ov = modal("Marker", `<div class="ed-form"><label>Label<input class="ed-in" data-f="label" value="${esc(m.label || "")}" maxlength="60"></label>`
      + `<label>Colour<input type="color" class="ed-color" data-f="color" value="${esc(m.color || "#ffb030")}"></label>`
      + `<label>Time<input class="ed-in" data-f="t" value="${E.fmtFine(m.t)}"></label></div>`,
      [["Delete", "danger", () => E.apply({ op: "delete_marker", id: m.id })], ["Cancel", "", null], ["Save", "primary", (ov) => {
        const label = $('[data-f="label"]', ov).value.trim(), color = $('[data-f="color"]', ov).value, t = parseTime($('[data-f="t"]', ov).value);
        E.apply({ op: "update_marker", id: m.id, set: { label, color, t: t == null ? m.t : t } }, "Edit marker");
      }]]);
    setTimeout(() => { const i = $('[data-f="label"]', ov); i && i.focus(); }, 0);
  };
  function parseTime(s) {
    s = String(s || "").trim(); if (!s) return null;
    const p = s.split(":").map(Number); if (p.some(isNaN)) return null;
    return p.reduce((a, v) => a * 60 + v, 0);
  }
  /** A small modal with buttons [[label, cls, fn(ov)]] (fn null = just close). Returns the overlay. */
  function modal(title, bodyHtml, buttons, cls, opts) {
    const ov = document.createElement("div"); ov.className = "confirm-ov ed-modal-ov" + (opts && opts.ovCls ? " " + opts.ovCls : "");
    ov.innerHTML = `<div class="confirm-box ed-modal ${cls || ""}" role="dialog" aria-modal="true" aria-label="${esc(title)}"><div class="confirm-title">${esc(title)}</div><div class="ed-modal-body">${bodyHtml}</div>`
      + `<div class="confirm-actions">${buttons.map((b, i) => `<button class="gal-btn ${b[1]}" data-i="${i}">${esc(b[0])}</button>`).join("")}</div></div>`;
    document.body.appendChild(ov);
    let closed = false;
    const close = () => { if (closed) return; closed = true; ov.remove(); document.removeEventListener("keydown", onKey, true); if (opts && opts.onClose) opts.onClose(); };
    const onKey = (e) => {
      if (e.key === "Escape") { e.preventDefault(); e.stopPropagation(); close(); }
      else if (e.key === "Enter" && !e.target.matches("textarea")) { const p = buttons.findIndex(b => b[1] === "primary"); if (p >= 0) { e.preventDefault(); e.stopPropagation(); const fn = buttons[p][2]; close(); fn && fn(ov); } }
      else e.stopPropagation();
    };
    document.addEventListener("keydown", onKey, true);
    ov.addEventListener("pointerdown", (e) => { if (e.target === ov) close(); });
    $$(".confirm-actions button", ov).forEach(b => b.addEventListener("click", () => { const fn = buttons[+b.dataset.i][2]; if (fn && fn(ov) === false) return; close(); }));
    ov._close = close;
    return ov;
  }
  E.modal = modal;

  // ── media add (probes in C# before the op lands) ──
  let _reqSeq = 0; const _reqs = new Map();
  window.onEditorApplied = (id, res) => { const r = _reqs.get(id); if (r) { _reqs.delete(id); r(res); } };
  E.applyMedia = (ops, label) => {
    if (!E.native) return Promise.resolve(E.localApply(ops, label));
    const id = "m" + (++_reqSeq);
    return new Promise((res) => {
      _reqs.set(id, (r) => { if (r && !r.ok && r.error) E.toast("Can't add that", r.error); res(r || { ok: false }); });
      E.bridge().EditorApplyMedia(JSON.stringify(ops), label || "", id);
    });
  };
  function trackEnd(trackId) { let e = 0; for (const it of E.items()) if (it.track === trackId) e = Math.max(e, E.end(it)); return e; }
  function firstTrack(kind) { return E.tracks().find(t => (t.kind || "video") === kind && !t.locked); }
  /** A video track free over [t, t+d], top-most first; else a new one (returned as {id, add}). */
  function freeVideoTrack(t, d, skip) {
    const vids = E.tracks().filter(x => (x.kind || "video") === "video" && !x.locked).reverse();
    for (const tr of vids) {
      if (skip && skip(tr)) continue;
      if (!E.items().some(i => i.track === tr.id && i.start < t + d - 1e-6 && E.end(i) > t + 1e-6)) return { id: tr.id };
    }
    let n = 1; while (E.track("v" + n)) n++;
    return { id: "v" + n, add: { op: "add_track", track: { id: "v" + n, kind: "video" } } };
  }
  /** m: {kind: clip|video|image|audio, name?, path?, dur?}; t/track from a drop (optional). */
  E.addMedia = async (m, t, track) => {
    if (!E.P) return;
    if (m.external) {   // pictures dropped in from outside (timeline): save them, then add them one after another
      let r = null;
      for (const p of await E.saveDroppedFiles(m.files)) {
        r = await E.addMedia({ kind: "image", path: p }, t, track);
        const it = r && r.ok && E.item((r.created || []).find(id => E.item(id)) || "");
        if (it) { t = E.end(it); track = it.track; }
      }
      return r;
    }
    const ops = [];
    let item;
    if (track === "+new") {   // dropped above the top video track: a new track there
      if (m.kind === "audio") track = null;
      else { let n = 1; while (E.track("v" + n) || E.item("v" + n)) n++; track = "v" + n; ops.push({ op: "add_track", track: { id: track, kind: "video" } }); }
    }
    if (m.kind === "clip" || m.kind === "video") {
      const tr = track || (firstTrack("video") || {}).id || "v1";
      item = { type: "video", track: tr, start: t != null ? t : trackEnd(tr) };
      if (m.kind === "clip") item.clip = m.name; else item.src = m.path;
    } else if (m.kind === "image") {
      const at = t != null ? t : E.snapFrame(E.pv.now());
      if (videoUnder(at)) {
        // over a video: a sticker (small, centred, popping in and out) on the first free track above
        const tr = track ? { id: track } : trackAbove(at, STICKER_DUR);
        if (tr.add) ops.push(tr.add);
        item = Object.assign({ type: "image", src: m.path, track: tr.id, start: at }, await stickerFields(m.path));
      } else {
        const tr = track ? { id: track } : freeVideoTrack(at, 5, (x) => x.id === ((firstTrack("video") || {}).id) && E.items().some(i => i.track === x.id));
        if (tr.add) ops.push(tr.add);
        item = { type: "image", src: m.path, track: tr.id, start: at, dur: 5 };
      }
    } else if (m.kind === "audio") {
      let tr = track || (firstTrack("audio") || {}).id;
      if (!tr) { let n = 1; while (E.track("a" + n)) n++; tr = "a" + n; ops.push({ op: "add_track", track: { id: tr, kind: "audio", name: "Music" } }); }
      item = { type: "audio", src: m.path, track: tr, start: t != null ? t : 0, duck: { on: true, by: ["mic", "chat"], db: -12, attack: 80, release: 400 } };
    }
    if (!item) return;
    ops.push({ op: "add_item", item });
    const r = await E.applyMedia(ops, m.kind === "audio" ? "Add music" : m.kind === "image" ? (item.anim ? "Add sticker" : "Add photo") : "Add clip");
    await afterAdd(r);
    if (r && item.dur) r.addedDur = item.dur;
    if (r && r.ok && item.anim) showPopped(item);
    return r;
  };
  /** A sticker added at the paused playhead starts its pop-in at alpha 0, so the frame there shows nothing: step the
   *  playhead to the end of the pop so it is seen at once. */
  function showPopped(item) {
    const d = +((item.anim && item.anim.in) || {}).dur || 0;
    if (pv.playing || !(d > 0) || Math.abs(pv.now() - item.start) > 1e-3) return;
    pv.seek(E.snapFrame(Math.min(item.start + d, item.start + item.dur - 1 / E.fps()))); tl.reveal(E.t);
  }
  // ── stickers: a photo added over a video comes in small (35 % of the frame height), centred, keeping its shape,
  // for 3 s, popping in and out. With nothing under the playhead it is still a full-frame photo. ──
  const STICKER_H = 0.35, STICKER_DUR = 3;
  // linear: the pop's back-out curve already overshoots; an "out" ease on top would finish it in a frame or two
  const STICKER_ANIM = () => ({ in: { type: "pop", dur: 0.3, ease: "linear" }, out: { type: "pop", dur: 0.25, ease: "linear" } });
  E.STICKER = { h: STICKER_H, dur: STICKER_DUR };
  /** Is a video (a clip) on screen at t, on any track? */
  function videoUnder(t) {
    return E.items().some(i => E.kind(i) === "video" && !i.hidden && t >= i.start - 1e-6 && t < E.end(i) - 1e-6 && !(E.track(i.track) || {}).hidden);
  }
  E.videoUnder = videoUnder;
  const _imgSize = new Map();
  /** A picture file's pixel size ({w, h}, or null when it cannot be read); cached per path. */
  E.imageSize = (path) => {
    if (_imgSize.has(path)) return _imgSize.get(path);
    const p = (async () => {
      const u = await E.mediaUrl(path); if (!u) return null;
      return new Promise((res) => {
        const im = new Image(); let to = 0;
        const done = (v) => { clearTimeout(to); res(v); };
        to = setTimeout(() => done(null), 4000);
        im.onload = () => done(im.naturalWidth > 0 ? { w: im.naturalWidth, h: im.naturalHeight } : null);
        im.onerror = () => done(null);
        im.src = u;
      });
    })();
    _imgSize.set(path, p);
    p.then((v) => { p.value = v; if (!v) _imgSize.delete(path); });
    return p;
  };
  /** The sticker's box in a variant's frame: STICKER_H of the height, the picture's shape, centred (at most 90 % wide). */
  function stickerBox(sz, variant) {
    const { w: W, h: H } = E.canvasSize(variant);
    const ar = sz && sz.w > 0 && sz.h > 0 ? sz.w / sz.h : 1;
    let h = STICKER_H, w = h * ar * H / W;
    if (w > 0.9) { h *= 0.9 / w; w = 0.9; }
    const r = (v) => Math.round(v * 10000) / 10000;
    return { x: r((1 - w) / 2), y: r((1 - h) / 2), w: r(w), h: r(h) };
  }
  E.stickerBox = stickerBox;
  /** What makes a photo a sticker: its box (main + its own phone box, so it keeps its size in 9:16), 3 s, pop in / out. */
  async function stickerFields(path) {
    const sz = await E.imageSize(path);
    return { box: stickerBox(sz, "main"), variants: { phone: { box: stickerBox(sz, "phone") } }, dur: STICKER_DUR, anim: STICKER_ANIM() };
  }
  // ── drops onto the preview: a layout gesture (side by side, stacked, picture in picture, on top) ──
  const DROP_ZONES = {
    left: { label: "Side by side", preset: "left", partner: "right" }, right: { label: "Side by side", preset: "right", partner: "left" },
    top: { label: "Stacked", preset: "top", partner: "bottom" }, bottom: { label: "Stacked", preset: "bottom", partner: "top" },
    "pip-tl": { label: "Picture in picture", preset: "pip-tl" }, "pip-tr": { label: "Picture in picture", preset: "pip-tr" },
    "pip-bl": { label: "Picture in picture", preset: "pip-bl" }, "pip-br": { label: "Picture in picture", preset: "pip-br" },
    center: { label: "On top" }, place: { label: "Place here" }, sticker: { label: "Sticker" },
  };
  const PIP = 0.3, PIP_M = 0.03;   // EditorOps.Layout
  const ZONE_BOX = {
    left: [0, 0, 0.5, 1], right: [0.5, 0, 0.5, 1], top: [0, 0, 1, 0.5], bottom: [0, 0.5, 1, 0.5],
    "pip-tl": [PIP_M, PIP_M, PIP, PIP], "pip-tr": [1 - PIP_M - PIP, PIP_M, PIP, PIP], "pip-bl": [PIP_M, 1 - PIP_M - PIP, PIP, PIP], "pip-br": [1 - PIP_M - PIP, 1 - PIP_M - PIP, PIP, PIP],
    center: [0, 0, 1, 1], place: [0, 0, 1, 1], sticker: [0.35, 0.325, 0.3, 0.35],
  };
  E.DROP_ZONES = DROP_ZONES; E.ZONE_BOX = ZONE_BOX;
  /** The zone under a normalized point. Main: the outer 30 % left/right is "side by side"; Phone (tall): the top
   *  and bottom bands are the big ones ("stacked" is the natural layout there). Corners: picture in picture. */
  function dropZoneAt(nx, ny, phone) {
    const sx = phone ? 0.2 : 0.3, sy = phone ? 0.34 : 0.22, cx = phone ? 0.24 : 0.17, cy = phone ? 0.13 : 0.24;
    const L = nx < cx, R = nx > 1 - cx, T = ny < cy, B = ny > 1 - cy;
    if ((L || R) && (T || B)) return "pip-" + (T ? "t" : "b") + (L ? "l" : "r");
    const dx = Math.min(nx, 1 - nx) / sx, dy = Math.min(ny, 1 - ny) / sy;
    if (dx >= 1 && dy >= 1) return "center";
    if (dx <= dy) return nx < 0.5 ? "left" : "right";
    return ny < 0.5 ? "top" : "bottom";
  }
  /** Hysteresis: the current zone holds until the cursor is a little past its edge, so the overlay never flickers. */
  function dropZone(nx, ny, phone, cur) {
    nx = Math.max(0, Math.min(1, nx)); ny = Math.max(0, Math.min(1, ny));
    const z = dropZoneAt(nx, ny, phone);
    if (!cur || z === cur || cur === "place") return z;
    const m = 0.03;
    for (const [dx, dy] of [[1, 0], [-1, 0], [0, 1], [0, -1], [1, 1], [1, -1], [-1, 1], [-1, -1]]) {
      const x = nx + dx * m, y = ny + dy * m;
      if (x >= 0 && x <= 1 && y >= 0 && y <= 1 && dropZoneAt(x, y, phone) === cur) return cur;
    }
    return z;
  }
  E.dropZone = dropZone;
  /** Pictures visible at the playhead in the shown variant (bottom first). */
  function picturesNow() {
    const T = pv.now();
    return pv.activeVisuals(T, E.variant).filter(it => hasPicture(it) && !E.geom(it, Math.max(0, T - it.start), E.variant).hidden);
  }
  /** The top-most full-frame picture under the playhead: the one a side-by-side / stacked drop shares the frame with. */
  function dropPartner() {
    const T = pv.now();
    for (const it of picturesNow().slice().reverse()) {
      const tr = E.track(it.track); if (tr && tr.locked) continue;
      const g = E.geom(it, Math.max(0, T - it.start), E.variant);
      if (g.auto || E.isFull(g.box)) return it;
    }
    return null;
  }
  /** The first free video track above every video item that [t, t+d] overlaps (bottom-most such track); else a new
   *  Video N on top. Never the end of Video 1. */
  function trackAbove(t, d) {
    const vids = E.tracks().filter(x => (x.kind || "video") === "video");   // bottom → top
    const hits = (tr) => E.items().some(i => i.track === tr.id && i.start < t + d - 1e-6 && E.end(i) > t + 1e-6);
    let top = -1; vids.forEach((tr, i) => { if (hits(tr)) top = i; });
    for (let i = top + 1; i < vids.length; i++) if (!vids[i].locked && !hits(vids[i])) return { id: vids[i].id };
    let n = 1; while (E.track("v" + n) || E.item("v" + n)) n++;
    return { id: "v" + n, add: { op: "add_track", track: { id: "v" + n, kind: "video" } } };
  }
  E.trackAbove = trackAbove;
  /** Drop a clip / video / photo on the preview: at the playhead, on its own track, laid out by the zone. One undo step. */
  E.dropOnStage = async (m, zone) => {
    if (!E.P || !m || !(m.kind === "clip" || m.kind === "video" || m.kind === "image")) return null;
    const T = E.snapFrame(Math.max(0, pv.now()));
    // a photo dropped "on top" of a video is a sticker
    const sticker = m.kind === "image" && (zone === "center" || zone === "sticker") && videoUnder(T);
    if (zone === "sticker" && !sticker) zone = "center";
    const Z = sticker ? DROP_ZONES.sticker : DROP_ZONES[zone] || DROP_ZONES.place;
    const dur = sticker ? STICKER_DUR : m.kind === "image" ? 5 : +m.dur > 0 ? +m.dur : 10;
    const tr = trackAbove(T, dur), partner = Z.partner ? dropPartner() : null;
    let id; do id = "i" + Math.random().toString(36).slice(2, 9); while (E.item(id) || E.track(id));
    const item = m.kind === "image" ? Object.assign({ type: "image", src: m.path, dur: 5 }, sticker ? await stickerFields(m.path) : null)
      : m.kind === "clip" ? { type: "video", clip: m.name } : { type: "video", src: m.path };
    Object.assign(item, { id, track: tr.id, start: T });
    const variant = E.variant === "main" ? undefined : E.variant;
    const ops = [];
    if (tr.add) ops.push(tr.add);
    ops.push({ op: "add_item", item });
    if (Z.preset) ops.push({ op: "layout", ids: [id], preset: Z.preset, variant });
    if (partner) ops.push({ op: "layout", ids: [partner.id], preset: Z.partner, variant });
    const r = await E.applyMedia(ops, Z.label);
    await afterAdd(r);
    if (r && r.ok && sticker) showPopped(item);
    return r;
  };
  /** The broadcast of an apply can land after its result: resolve with the created ITEM ids once they are in E.P. */
  E.whenCreated = (r) => new Promise((res) => {
    if (!r || !r.ok || !r.created || !r.created.length) return res([]);
    const ready = () => r.created.some(id => E.item(id)) || (E.rev >= (r.rev || 0));
    const done = () => res(r.created.filter(id => E.item(id)));
    if (ready()) return done();
    const t0 = performance.now();
    const poll = () => { if (ready() || performance.now() - t0 > 3000) done(); else setTimeout(poll, 16); };
    poll();
  });
  async function afterAdd(r) {
    const ids = await E.whenCreated(r);
    if (ids.length) { E.sel = new Set(ids); E.emitSel(); tl.flashIds(ids); }
    prepareMedia();
    return ids;
  }
  /** Proxies for smooth playback + decode the sound buffers the mixer needs. */
  function prepareMedia() {
    if (ui.proxy) for (const it of E.items()) if (it.src && E.kind(it) === "video") pv.requestProxy(it.src);
    paintProxyNote();
    for (const it of E.items()) { if (it.src && !it.clip) E.mediaUrl(it.src); }
    pv.preloadSounds();
  }
  E.addText = async (t) => {
    const at = t != null ? t : E.pv.now();
    const tr = freeVideoTrack(at, 4);
    const ops = []; if (tr.add) ops.push(tr.add);
    ops.push({ op: "add_item", item: { type: "text", track: tr.id, start: E.snapFrame(at), dur: 4 } });
    const r = await E.apply(ops, "Add text");
    await afterAdd(r);
    if (r && r.ok) setTimeout(() => { const ta = $(".ed-insp textarea[data-b='text.value']"); if (ta) { ta.focus(); ta.select(); } }, 60);
  };
  // ── effects pack: add things (the Effects menu, the bin's Effects button and the API all end in ops) ──
  /** A drawn item (text, shape, region) at the playhead on a free video track; selects it. */
  async function addDrawn(item, label, dur) {
    const at = E.snapFrame(E.pv.now()), d = dur || 4;
    const tr = freeVideoTrack(at, d);
    const ops = []; if (tr.add) ops.push(tr.add);
    ops.push({ op: "add_item", item: Object.assign({ track: tr.id, start: at, dur: d }, item) });
    const r = await E.apply(ops, label);
    return afterAdd(r);
  }
  E.addShape = async (kind) => {
    const ids = await addDrawn({ type: "shape", shape: { kind: kind || "rect", draw: { on: kind === "arrow" || kind === "line", dur: 0.6 } }, box: kind === "line" || kind === "arrow" ? { x: 0.3, y: 0.42, w: 0.4, h: 0.16 } : { x: 0.35, y: 0.3, w: 0.3, h: 0.4 } }, "Add " + (SHAPE_LABEL[kind] || "shape").toLowerCase());
    if (ids.length) setTimeout(() => E.focusSection("shape"), 60);
  };
  E.addRegion = async (mode) => {
    const ids = await addDrawn({ type: "region", region: { mode: mode === "pixelate" ? "pixelate" : "blur" } }, mode === "pixelate" ? "Add pixelate region" : "Add blur region");
    if (ids.length) setTimeout(() => E.focusSection("region"), 60);
  };
  E.addLowerThird = async () => {
    const at = E.snapFrame(E.pv.now()), tr = freeVideoTrack(at, 5);
    const ops = []; if (tr.add) ops.push(tr.add);
    ops.push({ op: "add_lower_third", track: tr.id, start: at, dur: 5 });
    const r = await E.apply(ops, "Add lower third");
    const ids = await afterAdd(r);
    if (ids.length) setTimeout(() => { const ta = $(".ed-insp textarea[data-b='text.value']"); if (ta) { ta.focus(); ta.select(); } }, 60);
  };
  E.addCounter = async () => {
    const ids = await addDrawn({ type: "text", text: { value: "Kills: {n}", align: "left", size: 0.06, counter: { on: true, mode: "markers", from: 0, step: 1, decimals: 0 } }, box: { x: 0.04, y: 0.05, w: 0.4, h: 0.12 } }, "Add counter", Math.max(4, E.duration() - E.pv.now()));
    if (ids.length) setTimeout(() => E.focusSection("counter"), 60);
  };
  const LOWER_THIRD_STYLE = (it) => ({
    box: { x: 0.04, y: 0.72, w: 0.56, h: 0.2 }, fadeIn: 0, fadeOut: 0,
    text: { align: "left", size: 0.06, subSize: 0.034, sub: (it.text && it.text.sub) || "Clutch of the night", accent: (it.text && it.text.accent) || "#ff3b30", subColor: "#d9d9de",
      outline: { on: false }, bg: { on: true, color: "#101014", opacity: 0.72, pad: 0.35, radius: 0.12 } },
    anim: { in: { type: "slideright", dur: 0.5, ease: "out" }, out: { type: "fade", dur: 0.4, ease: "out" } },
  });
  /** The clip under the playhead (the selected one first) for clip effects. */
  function clipAtPlayhead(pictures) {
    const T = E.pv.now(), ok = (i) => i && (pictures ? hasPicture(i) : E.kind(i) === "video" && !E.isHold(i)) && T >= i.start && T < E.end(i);
    const s = selOne(); if (ok(s)) return s;
    return pv.activeVisuals(T, E.variant).filter(ok).pop() || null;
  }
  async function freezeAt(it) {
    const r = await E.apply({ op: "freeze_frame", id: it.id, t: E.snapFrame(Math.max(it.start, Math.min(E.end(it) - 1 / E.fps(), E.pv.now()))), hold: ui.freezeHold || 2 }, "Freeze frame");
    if (r && r.ok) { const ids = await E.whenCreated(r); const hold = ids.map(E.item).find(i => i && E.isHold(i)); if (hold) { E.sel = new Set([hold.id]); E.emitSel(); tl.flashIds([hold.id]); } }
  }
  function clipFx(type) {
    const it = clipAtPlayhead(true); if (!it) { E.toast("Effects", "Put the playhead over a clip or photo first."); return; }
    const d = FX_DEF[type].dur, lt = Math.max(0, Math.min(Math.max(0, it.dur - Math.min(d, it.dur)), E.pv.now() - it.start));
    E.apply({ op: "update_item", id: it.id, set: { fx: (it.fx || []).concat([Object.assign({ type, t: r3(lt) }, FX_DEF[type])]) } }, FX_LABEL[type]);
    E.sel = new Set([it.id]); E.emitSel(); setTimeout(() => E.focusSection("camera"), 60);
  }
  /** The Effects menu (top bar and the bin's Effects button). */
  E.effectsMenu = (x, y) => {
    const clip = clipAtPlayhead(false), pic = clipAtPlayhead(true);
    E.menu(x, y, [
      ["Lower third", () => E.addLowerThird()],
      ["Counter (Kills: 1, 2, 3)", () => E.addCounter()],
      "-",
      ["Arrow", () => E.addShape("arrow")],
      ["Circle", () => E.addShape("ellipse")],
      ["Box", () => E.addShape("rect")],
      ["Line", () => E.addShape("line")],
      "-",
      ["Blur a region", () => E.addRegion("blur")],
      ["Pixelate a region", () => E.addRegion("pixelate")],
      "-",
      ["Freeze frame here (" + (ui.freezeHold || 2) + " s)", () => clip && freezeAt(clip), !clip],
      ["Shake here", () => clipFx("shake"), !pic],
      ["Zoom punch here", () => clipFx("punch"), !pic],
      ["Flash here", () => clipFx("flash"), !pic],
      ["Colour and looks", () => { E.sel = new Set([pic.id]); E.emitSel(); setTimeout(() => E.focusSection("color"), 60); }, !pic],
    ]);
  };
  E.addKeyframeAt = (it, t) => {
    if (!it || !E.isVisual(it)) return;
    const lt = Math.max(0, Math.min(it.dur, (t != null ? t : E.pv.now()) - it.start));
    const g = E.geom(it, lt, "main");
    E.apply([{ op: "set_keyframe", id: it.id, prop: "box", t: lt, value: g.box, ease: ui.kfEase }], "Keyframe");
  };
  // ── auto captions (C#: whisper on the clip's mic → chat → game sound; the result lands as one undoable op) ──
  const cap = { busy: false, item: "", phase: "", p: 0 };
  const capBusy = () => cap.busy;
  /** The clip to caption: the selected video, else the first one. */
  function capItem() { const s = selOne(); if (s && E.kind(s) === "video") return s; return E.items().find(i => E.kind(i) === "video") || null; }
  E.captionState = () => Object.assign({}, cap);
  // ── Settings > Automatic captions: off by default; the speech model downloads only after the user turns it on ──
  const SPEECH_MB = 205;
  const autoCaptionsOn = () => !!(SC && SC.state && SC.state.settings.autoCaptions === true);
  const fmtMB = (b) => Math.max(1, Math.round((+b || 0) / 1e6)) + " MB";
  function setAutoCaptions(on) {
    if (SC && SC.state) { SC.state.settings.autoCaptions = !!on; SC.save(); }
    paintSpeechRow();
    return E.native ? E.call("EditorSetAutoCaptions", !!on) : Promise.resolve(null);
  }
  E.setAutoCaptions = setAutoCaptions;
  function captionsPrompt(it, source) {
    modal("Automatic captions",
      `<p class="ed-modal-p">Sparta Clips can listen to a clip and write timed captions for it, word by word.</p>`
      + `<p class="ed-modal-p">This needs a speech model that is downloaded once (about ${SPEECH_MB} MB). It then runs only on this PC: your sound never leaves it.</p>`
      + `<p class="ed-modal-p ed-modal-muted">You can still type captions yourself without it. Change this any time in Settings.</p>`,
      [["Not now", "", null], ["Turn on and download", "primary", () => { setAutoCaptions(true).then(() => E.generateCaptions(it, source)); }]], "ed-capask");
  }
  // first start of this version: no saved choice yet -> on only when an earlier version already downloaded the model
  async function migrateAutoCaptions() {
    for (let i = 0; i < 200 && !window.__scBooted; i++) await new Promise(r => setTimeout(r, 50));
    if (!SC || !SC.state) return;
    const s = SC.state.settings;
    if (typeof s.autoCaptions !== "boolean") { s.autoCaptions = E.native ? !!(await E.call("EditorCaptionsReady")) : false; SC.save(); }
    if (E.native) E.call("EditorSetAutoCaptions", s.autoCaptions === true);
    paintSpeechRow();
  }
  E.migrateAutoCaptions = migrateAutoCaptions;
  E.paintSpeechRow = () => paintSpeechRow();
  let _speech = { st: "", p: 0 };
  async function paintSpeechRow(info) {
    const tg = $("#toggleAutoCaptions"), rm = $("#removeSpeechBtn"), hint = $("#autoCapHint");
    if (!tg) return;
    const on = autoCaptionsOn();
    tg.setAttribute("aria-checked", String(on));
    if (!info && E.native) info = await E.call("EditorSpeechModelInfo");
    const onDisk = !!(info && info.onDisk);
    if (rm) { rm.hidden = !(on && onDisk) || _speech.st === "download"; rm.textContent = "Remove speech model (" + fmtMB(info && info.bytes) + ")"; }
    if (hint) {
      if (!hint.dataset.base) hint.dataset.base = hint.textContent;
      hint.textContent = _speech.st === "download" ? "Downloading the speech model · " + Math.round(_speech.p * 100) + "%"
        : _speech.st === "failed" ? "The download failed. Check your connection, then switch it off and on to try again."
        : on && onDisk ? "On. The speech model is on this PC; Generate captions listens to a clip and writes its captions."
        : hint.dataset.base;
    }
  }
  window.onSpeechModel = (st, p, info) => {
    _speech = { st, p: +p || 0 };
    if (st === "done") { _speech.st = ""; E.toast("Automatic captions", "The speech model is ready.", "ok"); }
    if (st === "failed") E.toast("Automatic captions", "The speech model couldn't be downloaded. Check your connection.", "error");
    paintSpeechRow(info);
  };
  function wireSpeechRow() {
    const tg = $("#toggleAutoCaptions"), rm = $("#removeSpeechBtn");
    if (!tg || tg._wired) return; tg._wired = true;
    tg.addEventListener("click", async () => {
      const on = !autoCaptionsOn();
      await setAutoCaptions(on);
      if (on && E.native) { const info = await E.call("EditorSpeechModelInfo"); if (!(info && info.onDisk)) { _speech = { st: "download", p: 0 }; paintSpeechRow(info); E.call("EditorInstallSpeechModel"); } }
    });
    if (rm) rm.addEventListener("click", () => {
      modal("Remove the speech model?", `<p class="ed-modal-p">This deletes the speech model from this PC and turns automatic captions off. Captions you already made stay.</p>`,
        [["Cancel", "", null], ["Remove", "danger", async () => {
          const r = await E.call("EditorRemoveSpeechModel");
          if (r && r.removed) { setAutoCaptions(false); E.toast("Speech model removed", "Automatic captions are off.", "ok"); }
          else E.toast("Speech model", "It is in use right now. Try again when captions are done.", "warn");
          paintSpeechRow(r);
        }]]);
    });
    paintSpeechRow();
  }
  wireSpeechRow(); migrateAutoCaptions();

  E.generateCaptions = async (it, source) => {
    if (cap.busy) return;
    if (!it) { E.toast("Captions", "Add a clip first. Captions are made from its sound."); return; }
    if (!E.native) {   // browser preview: a cue to type into
      const r = await E.apply({ op: "add_caption", start: E.snapFrame(Math.max(it.start, E.pv.now())), dur: 2.5, text: "" }, "Add caption");
      if (r && r.ok && r.created) { E.sel = new Set(await E.whenCreated(r)); E.emitSel(); }
      return;
    }
    if (!autoCaptionsOn()) { captionsPrompt(it, source); return; }   // off: ask first, nothing downloads
    Object.assign(cap, { busy: true, item: it.id, phase: "listen", p: 0 });
    paintCaptionUi(); paintTools();
    try { await E.bridge().EditorGenerateCaptions(it.id, source || ui.capSrc || "auto"); }
    catch (e) { window.onEditorCaptionsFailed(it.id, String(e && e.message || e)); }
  };
  E.cancelCaptions = () => { if (cap.busy && E.native) E.bridge().EditorCancelCaptions(); };
  window.onEditorCaptionsProgress = (item, phase, p) => { Object.assign(cap, { busy: true, item: item || cap.item, phase: phase || "listen", p: Math.max(0, Math.min(1, +p || 0)) }); paintCaptionUi(); };
  window.onEditorCaptions = async (trackId, cues, style, info) => {   // already applied by C# through the store (one undo step)
    Object.assign(cap, { busy: false, phase: "", p: 0 });
    paintCaptionUi(); paintTools();
    const n = Array.isArray(cues) ? cues.length : 0;
    if (!n) { E.toast("Captions", "No speech found in that sound. Try another source (Mic, Chat or Game)."); renderInspector(); return; }
    E.toast("Captions ready", n + " caption" + (n === 1 ? "" : "s") + (info && info.source ? " from the " + info.source + " sound" : "") + ". Undo removes them in one step.");
    const tr = E.track(trackId); const first = tr && (tr.items || []).slice().sort((a, b) => a.start - b.start)[0];
    if (first) { tl.flashIds((tr.items || []).map(c => c.id)); if (!pv.playing) pv.seek(first.start); }
    renderInspector();
  };
  window.onEditorCaptionsFailed = (item, err) => {
    const was = cap.busy; Object.assign(cap, { busy: false, phase: "", p: 0 });
    paintCaptionUi(); paintTools();
    if (was || err) E.toast(/cancel/i.test(err || "") ? "Captions cancelled" : "Captions failed", /cancel/i.test(err || "") ? "Nothing was changed." : (err || "See the log."));
  };
  /** Live state of every "Generate captions" block in the inspector (button vs. progress + Cancel). */
  function paintCaptionUi() {
    for (const el of $$(".ed-capgen")) {
      el.classList.toggle("busy", cap.busy);
      const bar = $(".ed-capgen-bar > div", el), txt = $(".ed-capgen-t", el);
      if (bar) bar.style.width = (cap.p * 100).toFixed(1) + "%";
      if (txt) txt.textContent = cap.phase === "download" ? "Getting the speech model (once) · " + Math.floor(cap.p * 100) + "%" : "Listening · " + Math.floor(cap.p * 100) + "%";
    }
  }
  /** The captions block: where the words come from + the button (hugs its content) / the progress while it runs. */
  function capGenHtml(withSource) {
    bind("capSrc", () => ui.capSrc || "auto", (v) => { ui.capSrc = v; saveUi(); });
    return `<div class="ed-capgen${cap.busy ? " busy" : ""}">`
      + (withSource ? row("Listen to", select("capSrc", [["auto", "Best available"], ["mic", "Mic"], ["chat", "Chat"], ["game", "Game sound"]]), "Best available = your mic, then voice chat, then the game sound") : "")
      + `<div class="ed-capgen-go"><button class="gal-btn ed-btn-hug" data-act="gen-caps">${ICO.cc}<span>Generate captions</span></button></div>`
      + `<div class="ed-capgen-run"><div class="ed-capgen-row"><span class="ed-capgen-t">Listening · 0%</span><button class="ed-mini" data-act="cap-cancel">Cancel</button></div><div class="ed-capgen-bar"><div></div></div></div>`
      + `</div>`;
  }

  // ── selection fan-out ──
  E.emitSel = (light) => { tl.invalidate(); renderOverlay(); paintTools(); if (!light) renderInspector(); else clearTimeout(E._selT), E._selT = setTimeout(renderInspector, 60); };
  const selItems = () => [...E.sel].map(E.item).filter(Boolean);
  const selOne = () => { const s = selItems(); return s.length === 1 ? s[0] : null; };

  // ── layout ──
  function mount() {
    const host = $("#editorHost"); if (!host) return;
    mounted = true;
    host.innerHTML = `<div class="ed-root">
      <div class="ed-top" id="edTop">
        <div class="ed-proj"><label class="ed-name-wrap" title="Click to rename the project"><input class="ed-name" id="edName" spellcheck="false" aria-label="Project name" maxlength="80">${svg('<path d="M4 20h4L19 9l-4-4L4 16z"/><path d="M13 7l4 4"/>', 13)}</label>
          <span class="ed-status" id="edSaved" data-s="saved" title="Every change is saved automatically">${STATUS_ICO.saved}<span>Saved</span></span></div>
        <div class="ed-tsep" data-g="canvas"></div>
        <div class="seg ed-presets ed-tg" id="edPresets" data-g="canvas" title="Canvas shape (the layout stays relative)">${PRESETS.map(p => `<button class="seg-btn" data-p="${p}">${p}</button>`).join("")}</div>
        <div class="ed-tsep"></div>
        <div class="ed-hist"><button class="ed-ico-btn" id="edUndo" title="Undo (Ctrl+Z)">${svg('<path d="M9 14L4 9l5-5"/><path d="M4 9h11a5 5 0 010 10h-3"/>')}</button><button class="ed-ico-btn" id="edRedo" title="Redo (Ctrl+Y)">${svg('<path d="M15 14l5-5-5-5"/><path d="M20 9H9a5 5 0 000 10h3"/>')}</button></div>
        ${TOOL_GROUPS.map(g => `<div class="ed-tsep" data-g="${g.id}"></div><div class="ed-tg" data-g="${g.id}" role="group" aria-label="${esc(g.label)}">${g.tools.map(toolBtn).join("")}</div>`).join("")}
        <button class="ed-ico-btn ed-more-btn" id="edToolsMore" title="More tools" aria-haspopup="menu" hidden>${svg('<circle cx="5" cy="12" r="1.6" fill="currentColor"/><circle cx="12" cy="12" r="1.6" fill="currentColor"/><circle cx="19" cy="12" r="1.6" fill="currentColor"/>')}</button>
        <div class="ed-top-spacer"></div>
        ${SC ? SC.jobPillHTML() : ""}
        <button class="gal-btn ed-act" id="edQueueBtn" title="Render queue: exports waiting, running and done">${svg('<path d="M4 6h16M4 12h16M4 18h10"/>')}<span class="ed-act-l">Queue</span><span class="ed-badge" id="edQueueN" hidden></span></button>
        <button class="gal-btn ed-act" id="edShareBtn" title="Render the project and share it to Discord">${svg('<path d="M4 12v7a1 1 0 001 1h14a1 1 0 001-1v-7"/><path d="M16 6l-4-4-4 4M12 2v13"/>')}<span class="ed-act-l">Share</span></button>
        <button class="gal-btn primary ed-act" id="edExportBtn" title="Export the project to a video file (Ctrl+E)">${svg('<path d="M12 3v12M7 10l5 5 5-5"/><path d="M5 21h14"/>')}<span class="ed-act-l">Export</span></button>
      </div>
      <div class="ed-body" id="edBody" style="--bin-w:${ui.binW}px;--insp-w:${ui.inspW}px">
        <aside class="ed-bin">
          <div class="ed-tabs" role="tablist"><button data-tab="clips">Clips</button><button data-tab="media">Media</button><button data-tab="projects">Projects</button></div>
          <div class="ed-bin-body" id="edBin"></div>
        </aside>
        <div class="ed-vsplit" id="edSplitBin" data-side="bin" role="separator" aria-orientation="vertical" aria-label="Resize the media panel" title="Drag to resize · double-click to reset"></div>
        <section class="ed-center">
          <div class="ed-stage" id="edStage"><div class="ed-canvas-wrap" id="edCanvasWrap"><canvas id="edCanvas"></canvas><div class="ed-ov" id="edOv"></div></div>
            <div class="ed-empty" id="edEmpty" hidden><div class="ed-empty-t">Start with a clip</div><div class="ed-empty-s">Click a clip on the left (or drag it to the timeline). Add photos, music and text from the Media tab.</div></div>
            <div class="ed-fs-bar" id="edFsBar">
              <button class="ed-play-btn" id="edFsPlay" title="Play / pause (Space)">${svg('<path d="M7 5l12 7-12 7z" fill="currentColor"/>')}</button>
              <span class="ed-fs-time" id="edFsTime">0:00.00</span>
              <div class="ed-fs-scrub" id="edFsScrub" role="slider" aria-label="Playhead" tabindex="-1"><div class="ed-fs-track"><div class="ed-fs-fill" id="edFsFill"></div></div><div class="ed-fs-knob" id="edFsKnob"></div></div>
              <span class="ed-fs-time ed-fs-dur" id="edFsDur">0:00.00</span>
              <div class="seg ed-variant" id="edFsVariant" title="Main or phone version (P)"><button class="seg-btn" data-v="main">Main</button><button class="seg-btn" data-v="phone">${svg('<rect x="7" y="2" width="10" height="20" rx="2"/>', 13)} Phone</button></div>
              <input type="range" class="ed-vol" id="edFsVol" min="0" max="1" step="0.01" title="Preview volume">
              <button class="ed-ico-btn" id="edFsExit" title="Exit fullscreen (Esc)">${svg(FS_EXIT_ICON)}</button>
            </div></div>
          <div class="ed-transport">
            <div class="ed-time"><span id="edTime">0:00.00</span><span class="ed-time-d" id="edDur">/ 0:00.00</span></div>
            <div class="ed-play">
              <button class="ed-ico-btn" data-tp="start" title="Go to start (Home)">${svg('<path d="M6 5v14M18 6l-8 6 8 6z"/>')}</button>
              <button class="ed-ico-btn" data-tp="prev" title="One frame back (←) · Shift = 1 s">${svg('<path d="M15 6l-6 6 6 6"/>')}</button>
              <button class="ed-play-btn" data-tp="play" title="Play / pause (Space) · J K L">${svg('<path d="M7 5l12 7-12 7z" fill="currentColor"/>')}</button>
              <button class="ed-ico-btn" data-tp="next" title="One frame forward (→) · Shift = 1 s">${svg('<path d="M9 6l6 6-6 6"/>')}</button>
              <button class="ed-ico-btn" data-tp="end" title="Go to end (End)">${svg('<path d="M18 5v14M6 6l8 6-8 6z"/>')}</button>
            </div>
            <div class="ed-tp-right">
              <div class="seg ed-variant" id="edVariant" title="Preview and edit the normal video or the phone version (P)"><button class="seg-btn" data-v="main">Main</button><button class="seg-btn" data-v="phone">${svg('<rect x="7" y="2" width="10" height="20" rx="2"/>', 13)} Phone</button></div>
              <div class="ed-meter" id="edMeter" title="Loudness (LUFS, short-term). The export is levelled to the target when Loudness is on."><div class="ed-meter-bar"><div class="ed-meter-fill" id="edMeterFill"></div><div class="ed-meter-tgt" id="edMeterTgt"></div></div><span id="edMeterTxt">-- LUFS</span></div>
              <input type="range" class="ed-vol" id="edVol" min="0" max="1" step="0.01" title="Preview volume (only here, not in the export)">
              <button class="ed-ico-btn" id="edPrevRender" title="Render preview: a smooth, exact render of 10 s around the playhead (or the selection)">${svg('<rect x="3" y="5" width="18" height="14" rx="2"/><path d="M10 9l5 3-5 3z" fill="currentColor"/>')}</button>
              <button class="ed-ico-btn" id="edFsBtn" title="Fullscreen (F)" aria-label="Fullscreen">${svg(FS_ENTER_ICON)}</button>
              <button class="ed-ico-btn" id="edMore" title="Preview options">${svg('<circle cx="5" cy="12" r="1.6" fill="currentColor"/><circle cx="12" cy="12" r="1.6" fill="currentColor"/><circle cx="19" cy="12" r="1.6" fill="currentColor"/>')}</button>
            </div>
          </div>
        </section>
        <div class="ed-vsplit" id="edSplitInsp" data-side="insp" role="separator" aria-orientation="vertical" aria-label="Resize the inspector" title="Drag to resize · double-click to reset"></div>
        <aside class="ed-insp" id="edInsp"></aside>
      </div>
      <div class="ed-split" id="edSplit" role="separator" aria-orientation="horizontal" aria-label="Resize the timeline" title="Drag to resize · double-click to reset"></div>
      <div class="ed-tl" id="edTl" style="height:${ui.tlH}px"></div>
    </div>`;
    tl.mount($("#edTl"));
    pv.attach($("#edCanvas"));
    pv.proxy = ui.proxy; pv.setVolume(ui.vol);
    pv.onProxy = paintProxyNote;
    wireTop(); wireBin(); wireStage(); wireTransport(); wireFullscreen(); wireSplit(); wirePanels();
    new ResizeObserver(fitStage).observe($("#edStage"));
    new ResizeObserver(fitTop).observe($("#edTop"));
    E.paintTools = paintTools;
    E.on(onProject);
    E.onTime = onTime;
    E.onWave = () => tl.invalidate();
    window.onEditorJobs = onJobs;
    window.onEditorRemote = onRemote;
    window.onEditorProbe = window.onEditorProbe || (() => {});
    window.onEditorMediaPicked = onPicked;
    window.onEditorPreviewRendered = onPreviewRendered;
    meterLoop();
  }
  const FS_ENTER_ICON = '<path d="M4 9V4h5M15 4h5v5M20 15v5h-5M9 20H4v-5"/>';
  const FS_EXIT_ICON = '<path d="M9 4v5H4M20 9h-5V4M15 20v-5h5M4 15h5v5"/>';
  function svg(d, size) { const s = size || 15; return `<svg viewBox="0 0 24 24" width="${s}" height="${s}" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${d}</svg>`; }

  async function start() {
    if (!mounted) mount();
    if (!E.P) {
      if (E.native) {
        const st = await E.call("EditorAttach");
        if (st && st.project) E.setProject(Object.assign({ reset: true }, st));
        E.call("EditorJobList").then(l => l && onJobs(l));
      } else E.setProject({ project: E.demoProject(), rev: 1, reset: true });
      const u = (E.P && E.P.ui) || {};
      if (u.playhead) E.t = +u.playhead || 0;
      if (u.pps) { tl.pps = tl.target = +u.pps; tl.x0 = +u.x0 || 0; } else setTimeout(() => tl.fit(false), 30);
      if (u.variant === "phone" && E.hasPhone()) setVariant("phone");
    }
  }

  // ── project change ──
  let _lastProjId = null;
  function onProject(payload) {
    const P = E.P; if (!P) return;
    const nameEl = $("#edName"); if (nameEl && document.activeElement !== nameEl && nameEl.value !== (P.name || "")) { nameEl.value = P.name || ""; sizeName(); }
    $$("#edPresets .seg-btn").forEach(b => b.classList.toggle("on", b.dataset.p === P.canvas.preset));
    paintTools();
    const saved = $("#edSaved");
    if (saved && !E.native) paintSaved("unsaved");
    else if (saved && !payload.reset) { paintSaved("saving"); clearTimeout(saved._t); saved._t = setTimeout(() => paintSaved("saved"), 900); }
    $$(".ed-variant .seg-btn").forEach(b => b.classList.toggle("on", b.dataset.v === E.variant));
    if (E.variant === "phone" && !E.hasPhone()) setVariant("main");
    $("#edEmpty").hidden = E.items().length > 0;
    if (P.id !== _lastProjId) { _lastProjId = P.id; pv.release(); E.t = Math.min(E.t, E.duration()); if (ui.binTab === "projects") renderBin(); prepareMedia(); }
    else if (payload.changed && payload.changed.length) prepareMedia();
    fitStage(); renderInspector(); renderOverlay(); pv.invalidate(); pv.scheduleTextUpload();
    if (pv.playing) pv.restartAudio();
    // a change from the control API: show it
    if (payload.source && payload.source !== "ui" && payload.changed && payload.changed.length) {
      tl.flashIds(payload.changed);
      const first = payload.changed.map(E.item).filter(Boolean).sort((a, b) => a.start - b.start)[0];
      if (first && !pv.playing) pv.seek(first.start + Math.min(0.5, first.dur / 2));
      showApiNote(payload.label || "Change");
    }
    updateDur();
  }
  function showApiNote(label) {
    let n = $("#edApiNote");
    if (!n) { n = document.createElement("div"); n.id = "edApiNote"; n.className = "ed-api-note"; $("#edStage").appendChild(n); }
    n.textContent = "AI: " + label; n.classList.add("on");
    clearTimeout(n._t); n._t = setTimeout(() => n.classList.remove("on"), 2600);
  }
  function updateDur() { const d = $("#edDur"); if (d) d.textContent = "/ " + E.fmtFine(E.duration()); const f = $("#edFsDur"); if (f) f.textContent = E.fmtFine(E.duration()); }
  let _uiT = 0;
  function persistUi() { clearTimeout(_uiT); _uiT = setTimeout(() => E.native && E.call("EditorSetUi", JSON.stringify({ playhead: Math.round(E.t * 1000) / 1000, pps: Math.round(tl.target * 1000) / 1000, x0: Math.round(tl.x0 * 1000) / 1000, variant: E.variant })), 600); }
  let _lastT = -1;
  function onTime(T) {
    if (Math.abs(T - _lastT) < 1e-4) return;
    _lastT = T;
    const el = $("#edTime"); if (el) el.textContent = E.fmtFine(T);
    if (isFs()) paintFsTime(T);
    if (!pv.playing) { renderOverlay(); persistUi(); refreshInspectorValues(); paintTools(); }
  }

  // ── top bar ──
  function wireTop() {
    const nm = $("#edName");
    nm.addEventListener("keydown", (e) => { e.stopPropagation(); if (e.key === "Enter") nm.blur(); if (e.key === "Escape") { nm.value = E.P.name; sizeName(); nm.blur(); } });
    nm.addEventListener("input", () => sizeName());
    nm.addEventListener("focus", () => nm.select());
    nm.addEventListener("change", () => { const v = nm.value.trim(); if (v && v !== E.P.name) E.apply({ op: "set_project", set: { name: v } }, "Rename project"); else { nm.value = E.P.name || ""; sizeName(); } });
    $("#edPresets").addEventListener("click", (e) => { const b = e.target.closest("[data-p]"); if (b) E.apply({ op: "set_canvas", preset: b.dataset.p }, "Canvas " + b.dataset.p); });
    $("#edUndo").addEventListener("click", () => E.undo());
    $("#edRedo").addEventListener("click", () => E.redo());
    $("#edExportBtn").addEventListener("click", openExport);
    $("#edShareBtn").addEventListener("click", shareToDiscord);
    $("#edQueueBtn").addEventListener("click", (e) => toggleQueue(e.currentTarget));
    $("#edTop").addEventListener("click", (e) => { const b = e.target.closest("[data-tool-id]"); if (b && !b.disabled) runTool(b.dataset.toolId); });
    $("#edToolsMore").addEventListener("click", (e) => openToolsMore(e.currentTarget));
    if (SC) SC.paintJobPills();
    const pill = $("#edTop .job-pill");
    if (pill) new MutationObserver(() => fitTop()).observe(pill, { attributes: true, attributeFilter: ["hidden"] });
    paintTools();
  }
  function runTool(id) { const t = TOOLS.find(x => x.id === id); if (!t || (t.enabled && !t.enabled())) return; t.act(); paintTools(); }
  /** Enabled / active states of the quick tools (cheap: called on every project / selection / tool change). */
  function paintTools() {
    const top = $("#edTop"); if (!top) return;
    for (const b of top.querySelectorAll("[data-tool-id]")) {
      const t = TOOLS.find(x => x.id === b.dataset.toolId); if (!t) continue;
      const en = !t.enabled || !!t.enabled();
      if (b.disabled === en) b.disabled = !en;
      if (t.toggle) { const on = !!t.active(); b.setAttribute("aria-pressed", String(on)); b.classList.toggle("on", on); }
    }
    const u = $("#edUndo"), r = $("#edRedo");
    if (u) { u.disabled = !E.hist.canUndo; u.title = (E.hist.canUndo ? "Undo" + (E.hist.undoLabel ? ": " + E.hist.undoLabel : "") : "Nothing to undo") + "  (Ctrl+Z)"; u.setAttribute("aria-label", "Undo"); }
    if (r) { r.disabled = !E.hist.canRedo; r.title = (E.hist.canRedo ? "Redo" + (E.hist.redoLabel ? ": " + E.hist.redoLabel : "") : "Nothing to redo") + "  (Ctrl+Y)"; r.setAttribute("aria-label", "Redo"); }
  }
  /** Adaptive bar: show everything, then collapse groups (least used first) into "More" until nothing overflows. */
  let _collapsed = [];
  function fitTop() {
    const top = $("#edTop"); if (!top || !top.clientWidth) return;
    sizeName(true);
    const more = $("#edToolsMore");
    top.classList.remove("no-lbl-queue", "no-lbl-share");
    for (const el of top.querySelectorAll("[data-g]")) el.hidden = false;
    more.hidden = true;
    const over = () => top.scrollWidth > top.clientWidth + 0.5;
    _collapsed = [];
    for (const step of TOOL_COLLAPSE) {
      if (!over()) break;
      if (step.startsWith("lbl:")) top.classList.add("no-lbl-" + step.slice(4));
      else { for (const el of top.querySelectorAll(`[data-g="${step}"]`)) el.hidden = true; _collapsed.push(step); more.hidden = false; }
    }
    top.dataset.collapsed = _collapsed.join(" ");
  }
  E.fitTop = fitTop;
  function openToolsMore(anchor) {
    const r = anchor.getBoundingClientRect();
    const items = [];
    for (const gid of _collapsed) {
      if (items.length) items.push("-");
      if (gid === "canvas") { for (const p of PRESETS) items.push([(E.P.canvas.preset === p ? "✓ " : "") + "Canvas " + p, () => E.apply({ op: "set_canvas", preset: p }, "Canvas " + p)]); continue; }
      const g = TOOL_GROUPS.find(x => x.id === gid); if (!g) continue;
      for (const t of g.tools) {
        const en = !t.enabled || t.enabled();
        items.push([(t.toggle && t.active() ? "✓ " : "") + t.label + (t.key ? "  ·  " + t.key : ""), en ? () => runTool(t.id) : null, !en]);
      }
    }
    E.menu(r.left, r.bottom + 6, items);
  }
  function sizeName(noFit) {
    const nm = $("#edName"); if (!nm) return;
    // measure with a hidden span in the same font (canvas text metrics differ from the input's font fallback)
    let m = $("#edNameMeasure");
    if (!m) { m = document.createElement("span"); m.id = "edNameMeasure"; m.className = "ed-name-measure"; m.setAttribute("aria-hidden", "true"); nm.parentNode.appendChild(m); }
    m.textContent = nm.value || nm.placeholder || "Project";
    const cs = getComputedStyle(nm);
    const w = Math.ceil(m.getBoundingClientRect().width + parseFloat(cs.paddingLeft) + parseFloat(cs.paddingRight) + parseFloat(cs.borderLeftWidth) * 2) + 2;
    if (!m.getBoundingClientRect().width) return;   // not laid out (view hidden): the resize observer measures later
    const nw = clampN(w, 96, 260) + "px";
    if (nm.style.width !== nw) { nm.style.width = nw; if (!noFit) fitTop(); }
  }
  function paintSaved(state) {
    const s = $("#edSaved"); if (!s) return;
    const txt = { saved: "Saved", saving: "Saving…", unsaved: "Not saved" }[state];
    if (s.dataset.s === state) return;
    s.dataset.s = state; s.innerHTML = STATUS_ICO[state] + `<span>${txt}</span>`;
    s.title = state === "unsaved" ? "Browser preview: changes are not saved" : "Every change is saved automatically";
  }

  // ── quick tool actions (all through the store: undoable, visible to the API) ──
  function splitTargets() {
    const T = E.snapFrame(pv.now());
    let targets = selItems().filter(i => T > i.start + 0.02 && T < E.end(i) - 0.02);
    if (!targets.length) targets = [...E.items(), ...E.tracks().filter(t => t.kind === "captions").flatMap(t => t.items || [])].filter(i => { const tr = E.track(i.__cap || i.track); return tr && !tr.locked && T > i.start + 0.02 && T < E.end(i) - 0.02; });
    return targets;
  }
  function deleteSel() { if (E.sel.size) E.apply({ op: "delete_items", ids: [...E.sel] }); else if (E.selMarker) { E.apply({ op: "delete_marker", id: E.selMarker }); E.selMarker = null; } }
  function duplicateSel() { if (E.sel.size) E.apply({ op: "duplicate_items", ids: [...E.sel] }, "Duplicate"); }
  /** Delete the selection and pull everything after it on the same tracks left by the removed length. */
  function rippleDelete() {
    const sel = selItems(); if (!sel.length) return;
    const ids = new Set(sel.map(i => i.id));
    const ops = [{ op: "delete_items", ids: [...ids] }];
    const byTrack = new Map();
    for (const it of sel) { const k = it.__cap || it.track; (byTrack.get(k) || byTrack.set(k, []).get(k)).push(it); }
    const shift = new Map();   // id -> how far left
    for (const [trk, gone] of byTrack) {
      const tr = E.track(trk); if (!tr || tr.locked) continue;
      const pool = trk === (gone[0].__cap || null) ? (tr.items || []) : E.items().filter(i => i.track === trk);
      for (const o of pool) {
        if (ids.has(o.id)) continue;
        let d = 0; for (const g of gone) if (o.start >= E.end(g) - 1e-6) d += g.dur;
        if (d > 0) shift.set(o.id, (shift.get(o.id) || 0) + d);
      }
    }
    for (const [id, d] of shift) { const o = E.item(id) || findCaption(id); if (o) ops.push({ op: "move_item", id, start: Math.max(0, r4(o.start - d)) }); }
    E.apply(ops, "Ripple delete");
  }
  E.rippleDelete = rippleDelete;
  function findCaption(id) { for (const t of E.tracks()) if (t.kind === "captions") for (const c of t.items || []) if (c.id === id) return c; return null; }
  function pickMedia(kind) { if (E.native) E.bridge().EditorPickMedia(kind); else E.toast("Media", "Needs the app"); }
  function addMarker() { E.apply({ op: "add_marker", t: E.snapFrame(pv.now()) }, "Add marker"); }
  /** The item a quick cross fade goes onto: the selected one, if another item ends where it starts on its track. */
  function transitionTarget() {
    const it = selOne(); if (!it || E.isCaption(it) || it.trans) return null;
    const before = E.items().some(o => o !== it && o.track === it.track && Math.abs(E.end(o) - it.start) < 0.05);
    return before ? it : null;
  }
  function addTransition() { const it = transitionTarget(); if (it) E.apply({ op: "set_transition", id: it.id, type: "fade", dur: 0.5 }, "Cross fade"); }
  function toggleGrid() { ui.grid = !ui.grid; saveUi(); paintGrid(); paintTools(); }
  function paintGrid() { const w = $("#edCanvasWrap"); if (w) w.classList.toggle("grid", !!ui.grid); }
  function toggleLoudness() { const lo = E.P.output.loudness || { on: true, lufs: -14 }; const on = lo.on === false; E.apply({ op: "set_project", set: { output: { loudness: { on, lufs: lo.lufs || -14 } } } }, on ? "Loudness on" : "Loudness off"); }

  // ── bin ──
  function wireBin() {
    $$(".ed-tabs button").forEach(b => b.addEventListener("click", () => { ui.binTab = b.dataset.tab; saveUi(); renderBin(); }));
    // Live hover previews on the clip cards (the shared player in web/hover-preview.js). Paused while the editor plays
    // back, so it never competes with the main preview for decoding; a drag to the timeline stops it.
    const bin = $("#edBin");
    if (bin && window.SCHover) window.SCHover.attach(bin, {
      card: ".ed-clip", thumb: ".ed-clip-th", name: el => el.dataset.name || "", scroller: bin,
      blocked: () => !!pv.playing || !visible || (SC && SC.view !== "editor"),
    });
    renderBin();
  }
  E.refreshBin = () => { if (mounted && visible) renderBin(); };
  let _picked = [];
  async function renderBin() {
    $$(".ed-tabs button").forEach(b => b.classList.toggle("on", b.dataset.tab === ui.binTab));
    const box = $("#edBin"); if (!box) return;
    if (ui.binTab === "clips") {
      const clips = (SC ? SC.clips() : []).filter(c => !/\.(mic|chat)\.wav$/i.test(c.name));
      const q = ui.search.toLowerCase();
      const list = clips.filter(c => !q || c.name.toLowerCase().includes(q) || SC.clipTitle(c.name).toLowerCase().includes(q));
      box.innerHTML = `<div class="ed-bin-search"><input class="ed-in" id="edBinSearch" placeholder="Search clips" value="${esc(ui.search)}"></div>`
        + (list.length ? `<div class="ed-clips">` + list.map(c => {
          const th = SC.thumb(c.name); if (!th) SC.ensureThumb(c.name);
          const nm = clipLines(c);
          return `<div class="ed-clip" draggable="true" data-name="${esc(c.name)}" title="${esc(c.name)}\nClick to add at the end, or drag onto the timeline">`
            + `<div class="ed-clip-th"${th ? ` style="background-image:url('${esc(th)}')"` : ""}>${nm.kind !== "Replay" ? `<span class="ed-clip-k">${esc(nm.kind)}</span>` : ""}<span class="ed-clip-d">${SC.clipDur(c.duration || 0)}</span><span class="ed-clip-add" aria-hidden="true">+</span></div>`
            + `<div class="ed-clip-t">${esc(nm.title)}</div><div class="ed-clip-m">${esc(nm.meta)}</div></div>`;
        }).join("") + `</div>` : `<div class="ed-bin-empty">${clips.length ? "No clips match." : "No clips yet. Recordings and replays show up here."}</div>`);
      const s = $("#edBinSearch", box);
      s.addEventListener("input", () => { ui.search = s.value; clearTimeout(s._t); s._t = setTimeout(() => { const pos = s.selectionStart; renderBin().then(() => { const n = $("#edBinSearch"); if (n) { n.focus(); n.setSelectionRange(pos, pos); } }); }, 120); });
      s.addEventListener("keydown", (e) => e.stopPropagation());
      $$(".ed-clip", box).forEach(el => {
        const name = el.dataset.name, c = SC.clip(name);
        el.addEventListener("click", () => E.addMedia({ kind: "clip", name }));
        el.addEventListener("dragstart", (e) => { E.dragMedia = { kind: "clip", name, dur: (c && c.duration) || 10 }; e.dataTransfer.setData("text/plain", name); e.dataTransfer.effectAllowed = "copy"; });
        el.addEventListener("dragend", () => { E.dragMedia = null; tl.dropGhost = null; tl.snapLine = null; tl.invalidate(); E.clearStageDrop(); });
      });
      if (window.SCHover) window.SCHover.scan(box);   // rebuilt cards: re-observe them for the warm queue
    } else if (ui.binTab === "media") {
      const used = new Map();
      for (const it of E.items()) if (it.src && !it.clip) used.set(it.src, E.kind(it));
      for (const p of _picked) if (!used.has(p.path)) used.set(p.path, p.kind);
      box.innerHTML = `<div class="ed-media-btns">`
        + `<button class="gal-btn" data-pick="image" title="Add photos, GIFs and stickers (PNG, JPG, WebP, GIF). Ctrl+V pastes a copied picture">${svg('<rect x="3" y="4" width="18" height="16" rx="2"/><circle cx="9" cy="10" r="2"/><path d="M21 16l-5-5-9 9"/>')}<span>Photo</span></button>`
        + `<button class="gal-btn" data-pick="audio" title="Add music (MP3, WAV, M4A, FLAC, OGG)">${ICO.note}<span>Music</span></button>`
        + `<button class="gal-btn" data-pick="video" title="Add a video file from anywhere">${ICO.film}<span>Video</span></button>`
        + `<button class="gal-btn" data-add-text title="Add a text title at the playhead (T)"><b style="font-size:14px">T</b><span>Text</span></button>`
        + `<button class="gal-btn" data-add-cap title="Add captions (auto-captions when available)">${ICO.cc}<span>Captions</span></button>`
        + `<button class="gal-btn" data-add-fx title="Lower third, counter, shapes, blur, freeze frame, shake, looks">${svg('<path d="M12 3l1.8 4.7L18.5 9.5l-4.7 1.8L12 16l-1.8-4.7L5.5 9.5l4.7-1.8z"/>')}<span>Effects</span></button></div>`
        + (used.size ? `<div class="ed-media-list">` + [...used].map(([p, k]) => `<div class="ed-media" draggable="true" data-path="${esc(p)}" data-kind="${k}" title="${esc(p)}&#10;Click to add, or drag onto the timeline"><span class="ed-media-ico">${k === "audio" ? ICO.note : k === "image" ? svg('<rect x="3" y="4" width="18" height="16" rx="2"/><circle cx="9" cy="10" r="2"/><path d="M21 16l-5-5-9 9"/>') : ICO.film}</span><span class="ed-media-n">${esc(E.fileName(p))}</span></div>`).join("") + `</div>`
          : `<div class="ed-bin-empty">Photos, music and videos you add show up here.<br>Copied a picture or a meme? Press <b>Ctrl+V</b> to paste it at the playhead.</div>`);
      $$("[data-pick]", box).forEach(b => b.addEventListener("click", () => E.native ? E.bridge().EditorPickMedia(b.dataset.pick) : E.toast("Media", "Needs the app")));
      $("[data-add-text]", box).addEventListener("click", () => E.addText());
      $("[data-add-cap]", box).addEventListener("click", () => E.generateCaptions(capItem(), ui.capSrc));
      $("[data-add-fx]", box).addEventListener("click", (e) => { const r = e.currentTarget.getBoundingClientRect(); E.effectsMenu(r.left, r.bottom + 4); });
      $$(".ed-media", box).forEach(el => {
        const m = { kind: el.dataset.kind, path: el.dataset.path, dur: el.dataset.kind === "image" ? 5 : 10 };
        el.addEventListener("click", () => E.addMedia(m));
        el.addEventListener("dragstart", (e) => { E.dragMedia = m; if (m.kind === "image") E.imageSize(m.path); e.dataTransfer.setData("text/plain", m.path); e.dataTransfer.effectAllowed = "copy"; });
        el.addEventListener("dragend", () => { E.dragMedia = null; tl.dropGhost = null; tl.snapLine = null; tl.invalidate(); E.clearStageDrop(); });
      });
    } else {
      const list = E.native ? (await E.call("EditorListProjects")) || [] : [];
      box.innerHTML = `<div class="ed-media-btns"><button class="gal-btn primary" id="edNewProj" title="Start a new, empty project">${svg('<path d="M12 5v14M5 12h14"/>')}<span>New project</span></button></div>`
        + `<div class="ed-projs">` + list.map(p => {
          const th = p.thumb && SC ? SC.thumb(p.thumb) : "";
          return `<div class="ed-proj-row${p.current ? " on" : ""}" data-id="${esc(p.id)}"><div class="ed-proj-th"${th ? ` style="background-image:url('${esc(th)}')"` : ""}></div>`
            + `<div class="ed-proj-info"><div class="ed-proj-n">${esc(p.name || "Project")}</div><div class="ed-proj-m">${p.items} item${p.items === 1 ? "" : "s"} · ${E.fmt(p.duration || 0)} · ${esc(p.preset || "")} · ${relTime(p.modified)}</div></div>`
            + `<button class="ed-ico-btn ed-proj-del" title="Delete this project (the clips stay)">${svg('<path d="M4 7h16M10 11v6M14 11v6M6 7l1 13h10l1-13M9 7V4h6v3"/>')}</button></div>`;
        }).join("") + `</div>`;
      $("#edNewProj").addEventListener("click", newProjectDialog);
      $$(".ed-proj-row", box).forEach(r => {
        r.addEventListener("click", async (e) => {
          if (e.target.closest(".ed-proj-del")) return;
          if (r.classList.contains("on")) return;
          pv.pause(); await E.call("EditorOpenProject", r.dataset.id); renderBin(); setTimeout(() => tl.fit(false), 30);
        });
        r.querySelector(".ed-proj-del").addEventListener("click", async () => {
          const ok = SC ? await SC.confirmDouble({ title: "Delete project?", body: "The project file is deleted. Your clips, photos and music are not touched.", confirmLabel: "Delete", secondLabel: "Really delete" }) : true;
          if (!ok) return;
          await E.call("EditorDeleteProject", r.dataset.id); renderBin();
        });
      });
    }
  }
  /** A bin card's two short lines: the game, then "Replay · 14 Dec 14:13" (today: just the time). */
  function clipLines(c) {
    const p = SC.parseClip(c.name), kind = (c.edited ? "Edited" : SC.clipKind(c.name)) || "Recording";
    const d = p.date || (c.modified ? new Date(c.modified) : null);
    const today = d && d.toDateString() === new Date().toDateString();
    const when = d ? (today ? "Today" : d.toLocaleDateString([], { day: "numeric", month: "short" })) + " · " + d.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" }) : "";
    const title = p.game || String(c.name).replace(/\.[^.]+$/, "").replace(/_/g, " ");
    return { title, meta: when, kind };
  }
  function relTime(ms) { const s = (Date.now() - (+ms || 0)) / 1000; if (s < 60) return "just now"; if (s < 3600) return Math.floor(s / 60) + " min ago"; if (s < 86400) return Math.floor(s / 3600) + " h ago"; return Math.floor(s / 86400) + " d ago"; }
  function notePicked(kind, p) { if (!_picked.some(x => x.path === p)) _picked.push({ path: p, kind: kind === "video" ? "video" : kind }); }
  let _pickAt = null;   // "Add photo…" from a menu: the time it was asked at
  function onPicked(kind, paths) {
    const at0 = _pickAt; _pickAt = null;
    if (!paths || !paths.length) return;
    for (const p of paths) notePicked(kind, p);
    (async () => { let t = E.snapFrame(at0 != null ? at0 : E.pv.now()); for (const p of paths) { const r = await E.addMedia({ kind: kind === "video" ? "video" : kind, path: p }, kind === "image" ? t : null); if (kind === "image" && r && r.ok) t += r.addedDur || 5; } renderBin(); })();
  }
  function newProjectDialog() {
    let preset = "21:9";
    const ov = modal("New project", `<div class="confirm-body">Pick the shape of the video. You can change it later and the layout follows.</div>`
      + `<div class="exp-seg ed-np-seg">${PRESETS.map(p => `<button class="share-opt${p === preset ? " on" : ""}" data-p="${p}">${p}<small>${({ "21:9": "Ultrawide", "16:9": "Widescreen", "4:3": "Classic", "9:16": "Phone", "1:1": "Square" })[p]}</small></button>`).join("")}</div>`
      + `<label class="ed-form-row">Name <input class="ed-in" id="edNpName" placeholder="Project" maxlength="80"></label>`,
      [["Cancel", "", null], ["Create", "primary", (ov) => { E.call("EditorNewProject", preset, $("#edNpName", ov).value.trim()).then(() => { renderBin(); setTimeout(() => tl.fit(false), 30); }); }]]);
    $$(".ed-np-seg .share-opt", ov).forEach(b => b.addEventListener("click", () => { preset = b.dataset.p; $$(".ed-np-seg .share-opt", ov).forEach(x => x.classList.toggle("on", x === b)); }));
    setTimeout(() => $("#edNpName", ov).focus(), 0);
  }

  // ── stage (preview + handles) ──
  function fitStage() {
    const st = $("#edStage"), wrap = $("#edCanvasWrap"); if (!st || !wrap || !E.P) return;
    const r = st.getBoundingClientRect(); if (r.width < 10 || r.height < 10) return;
    const { w, h } = E.canvasSize();
    const pad = isFs() ? 0 : 16, s = Math.min((r.width - pad * 2) / w, (r.height - pad * 2) / h);
    const cw = Math.max(20, Math.floor(w * s)), ch = Math.max(20, Math.floor(h * s));
    wrap.style.width = cw + "px"; wrap.style.height = ch + "px";
    pv.resize(cw, ch);
    renderOverlay();
  }
  function stageRect() { const c = $("#edCanvas"); return c ? c.getBoundingClientRect() : null; }
  /** The item's on-screen rect at the playhead (normalized box) for the current variant. */
  function liveGeom(it) { const T = pv.now(); return E.geom(it, Math.max(0, Math.min(it.dur, T - it.start)), E.variant); }
  function itemVisibleNow(it) { const T = pv.now(); return T >= it.start && T < E.end(it); }
  let _ovSig = "";
  function renderOverlay() {
    const ov = $("#edOv"); if (!ov || !E.P) return;
    const it = selOne();
    const show = it && E.isVisual(it) && !E.isCaption(it) && itemVisibleNow(it) && !pv.playing && !isFs();
    const crop = show && ui.crop && hasPicture(it);
    if (!show) { if (_ovSig) { ov.innerHTML = ""; _ovSig = ""; } pv.cropEdit = null; return; }
    const g = liveGeom(it);
    const W = ov.clientWidth, H = ov.clientHeight;
    let r;
    if (crop) {
      // crop mode: the whole source is shown (contain) inside the box; the crop window is edited on it
      pv.cropEdit = it.id;
      const full = fullSourceRect(it, g, W, H);
      const c = g.crop;
      r = { x: full.x + c.x * full.w, y: full.y + c.y * full.h, w: c.w * full.w, h: c.h * full.h };
      ov._full = full;
    } else {
      pv.cropEdit = null;
      r = g.auto === "cover" || g.auto === "blur" ? { x: 0, y: 0, w: W, h: H } : { x: g.box.x * W, y: g.box.y * H, w: g.box.w * W, h: g.box.h * H };
    }
    const sig = [it.id, crop, Math.round(r.x), Math.round(r.y), Math.round(r.w), Math.round(r.h), W, H, g.auto, _viewHint].join("|");
    if (sig === _ovSig) return;
    _ovSig = sig;
    const hs = ["nw", "n", "ne", "e", "se", "s", "sw", "w"];
    ov.innerHTML = (crop ? `<div class="ed-crop-mask" style="clip-path:polygon(0 0,100% 0,100% 100%,0 100%,0 0,${r.x}px ${r.y}px,${r.x}px ${r.y + r.h}px,${r.x + r.w}px ${r.y + r.h}px,${r.x + r.w}px ${r.y}px,${r.x}px ${r.y}px)"></div>` : "")
      + `<div class="ed-box${crop ? " crop" : ""}${g.auto ? " auto" : ""}" style="left:${r.x}px;top:${r.y}px;width:${r.w}px;height:${r.h}px">`
      + (crop ? `<div class="ed-thirds"></div>` : "")
      + (g.auto ? `<div class="ed-box-hint">Drag to move · scroll to zoom</div>` : hs.map(h => `<div class="ed-h ed-h-${h}" data-h="${h}"></div>`).join("")
        + (!crop && hasPicture(it) && r.w >= 290 && r.h >= 70 ? `<div class="ed-box-hint ed-box-hint-hover">Ctrl+drag moves the picture · scroll zooms</div>` : ""))
      + (_viewHint && r.w >= 180 && r.h >= 40 ? `<div class="ed-box-hint ed-box-hint-warn">${esc(_viewHint)}</div>` : "")
      + `</div><div class="ed-guides"></div>`;
    if (_guideLines.length) drawGuides(_guideLines);   // a drag re-renders the box: keep its guide lines
  }
  function fullSourceRect(it, g, W, H) {
    const sw = +it.srcW || (E.kind(it) === "image" ? +it.srcW : 0) || 16, sh = +it.srcH || 9;
    const bx = g.box.x * W, by = g.box.y * H, bw = g.box.w * W, bh = g.box.h * H;
    const s = Math.min(bw / sw, bh / sh);
    return { x: bx + (bw - sw * s) / 2, y: by + (bh - sh * s) / 2, w: sw * s, h: sh * s };
  }
  function wireStage() {
    const ov = $("#edOv");
    ov.addEventListener("pointerdown", stageDown);
    ov.addEventListener("wheel", phoneZoom, { passive: false });
    ov.addEventListener("dblclick", (e) => {
      const it = pickAt(e); if (!it) return;
      if (E.kind(it) === "text") { E.sel = new Set([it.id]); E.emitSel(); setTimeout(() => { const ta = $(".ed-insp textarea[data-b='text.value']"); ta && (ta.focus(), ta.select()); }, 30); }
      else if (E.kind(it) === "shape" || E.kind(it) === "region") { E.sel = new Set([it.id]); E.emitSel(); setTimeout(() => E.focusSection(E.kind(it)), 30); }
      else { ui.crop = !ui.crop; renderOverlay(); renderInspector(); }
    });
    ov.addEventListener("contextmenu", (e) => {
      e.preventDefault();
      const it = pickAt(e);
      const pics = [["Add photo…", () => E.pickPhoto()], ["Paste image  (Ctrl+V)", () => E.pasteImage()]];
      if (!it) { if (E.P) E.menu(e.clientX, e.clientY, pics); return; }
      E.sel = new Set([it.id]); E.emitSel();
      E.menu(e.clientX, e.clientY, [
        ...LAYOUTS.slice(0, 6).map(([k, l]) => [l, () => layout(k)]),
        "-",
        [ui.crop ? "Done cropping" : "Crop  (double-click)", () => { ui.crop = !ui.crop; renderOverlay(); renderInspector(); }],
        ...(hasPicture(it) && E.openCropDialog ? [["Crop and resize…", () => E.openCropDialog(it)]] : []),
        ["Keyframe here  (Shift+K)", () => E.addKeyframeAt(it)],
        ["Delete", () => E.apply({ op: "delete_items", ids: [it.id] })],
        "-",
        ...pics,
      ]);
    });
    // drops onto the stage: clips, videos and photos are a layout gesture (zones); music is added at the playhead
    const st = $("#edStage");
    const over = (e) => {
      if (!E.dragMedia) return;
      e.preventDefault(); e.dataTransfer.dropEffect = "copy";
      stageDragOver(e);
    };
    st.addEventListener("dragenter", over);   // the first event over the preview is a dragenter alone: show the zone at once
    st.addEventListener("dragover", over);
    st.addEventListener("dragleave", (e) => {
      if (e.relatedTarget && st.contains(e.relatedTarget)) return;
      const r = st.getBoundingClientRect();
      if (!e.relatedTarget && e.clientX > r.left && e.clientX < r.right && e.clientY > r.top && e.clientY < r.bottom) return;
      E.clearStageDrop();
    });
    st.addEventListener("drop", async (e) => {
      if (!E.dragMedia) return;
      e.preventDefault();
      let m = E.dragMedia; const zone = _drop.zone || stageZone(e, null);
      E.dragMedia = null; E.clearStageDrop();
      if (m.external) {
        // pictures from a browser / Explorer: saved into the project's media folder first
        const paths = await E.saveDroppedFiles(e.dataTransfer.files);
        if (!paths.length) return;
        const r = await E.dropOnStage({ kind: "image", path: paths[0] }, zone);
        let t = E.snapFrame(pv.now()) + ((r && r.ok && E.item((r.created || [])[0]) || {}).dur || 5);
        for (const p of paths.slice(1)) { const r2 = await E.addMedia({ kind: "image", path: p }, t); t += (r2 && r2.addedDur) || 5; }
        return;
      }
      if (m.kind === "audio") E.addMedia(m, pv.now());
      else E.dropOnStage(m, zone);
    });
  }
  // the drop overlay: a ghost of where the new item lands (+ a faint outline of the picture it shares the frame with)
  const _drop = { zone: null, raw: null, sig: "" };
  function stageZone(e, cur) {
    if (!picturesNow().length) return "place";
    const r = stageRect(); if (!r || r.width < 2) return "center";
    return dropZone((e.clientX - r.left) / r.width, (e.clientY - r.top) / r.height, E.variant === "phone", cur);
  }
  function stageDragOver(e) {
    const m = E.dragMedia;
    if (!m || m.kind === "audio" || isFs()) { E.clearStageDrop(); return; }
    const raw = stageZone(e, _drop.raw);
    // a photo "on top" of a video becomes a sticker: the ghost shows its size
    const zone = raw === "center" && m.kind === "image" && videoUnder(E.snapFrame(pv.now())) ? "sticker" : raw;
    _drop.raw = raw; _drop.zone = zone;
    const partner = DROP_ZONES[zone].partner ? dropPartner() : null;
    let box = ZONE_BOX[zone];
    if (zone === "sticker") {
      const sz = m.path && E.imageSize(m.path), b = stickerBox(sz && sz.value, E.variant);
      box = [b.x, b.y, b.w, b.h];
      if (sz && sz.value === undefined) sz.then(() => { if (_drop.zone === "sticker") { _drop.sig = ""; stageDragOver(e); } });
    }
    const sig = zone + "|" + (partner ? partner.id : "") + "|" + box.join();
    if (sig === _drop.sig) return;
    _drop.sig = sig;
    const wrap = $("#edCanvasWrap"); if (!wrap) return;
    let el = $("#edDrop");
    if (!el) { el = document.createElement("div"); el.id = "edDrop"; el.className = "ed-drop"; wrap.appendChild(el); }
    const pct = (b) => `left:${(b[0] * 100).toFixed(3)}%;top:${(b[1] * 100).toFixed(3)}%;width:${(b[2] * 100).toFixed(3)}%;height:${(b[3] * 100).toFixed(3)}%`;
    el.dataset.zone = zone;
    el.innerHTML = (partner ? `<div class="ed-drop-other" style="${pct(ZONE_BOX[DROP_ZONES[zone].partner])}"></div>` : "")
      + `<div class="ed-drop-ghost${box[2] < 0.5 ? " small" : ""}" style="${pct(box)}"><span class="ed-drop-label">${esc(DROP_ZONES[zone].label)}</span></div>`;
  }
  E.clearStageDrop = () => {
    _drop.zone = null; _drop.raw = null; _drop.sig = "";
    const el = $("#edDrop"); if (el) el.remove();
  };
  // ── pictures from outside the app (a browser, Explorer): dragged onto the preview / timeline, or pasted (Ctrl+V) ──
  const PIC_RE = /\.(png|jpe?g|webp|gif|bmp)$/i;
  const dtHasFiles = (e) => !!(e.dataTransfer && [...(e.dataTransfer.types || [])].includes("Files"));
  const dtHasPicture = (e) => [...((e.dataTransfer && e.dataTransfer.items) || [])].some(i => i.kind === "file" && /^image\//.test(i.type || ""));
  function onOutsideDrag(e) {
    if (!dtHasFiles(e) || !visible) return;
    if (!E.dragMedia && dtHasPicture(e)) E.dragMedia = { kind: "image", external: true, dur: 5 };
  }
  function endOutsideDrag() {
    if (!(E.dragMedia && E.dragMedia.external)) return;
    E.dragMedia = null; E.clearStageDrop(); tl.dropGhost = null; tl.snapLine = null; tl.invalidate();
  }
  document.addEventListener("dragenter", onOutsideDrag, true);
  document.addEventListener("dragover", onOutsideDrag, true);
  // a file dropped anywhere else must never open in the window (WebView2 would navigate to it)
  document.addEventListener("dragover", (e) => { if (dtHasFiles(e) && !e.defaultPrevented) { e.preventDefault(); e.dataTransfer.dropEffect = "none"; } });
  document.addEventListener("drop", (e) => { if (dtHasFiles(e) && !e.defaultPrevented) e.preventDefault(); endOutsideDrag(); });
  document.addEventListener("dragleave", (e) => {
    if (e.clientX <= 0 || e.clientY <= 0 || e.clientX >= innerWidth || e.clientY >= innerHeight) endOutsideDrag();
  });
  /** Dropped picture files (File objects, no paths) → saved into the project's media folder → their paths. */
  E.saveDroppedFiles = async (files) => {
    const list = [...(files || [])].filter(f => /^image\//.test(f.type || "") || PIC_RE.test(f.name || ""));
    if (!list.length) { E.toast("Can't add that", "Only pictures can be dropped in from outside. Use + Video or + Audio for the rest."); return []; }
    const out = [];
    for (const f of list) {
      const data = await new Promise((res) => { const fr = new FileReader(); fr.onload = () => res(fr.result); fr.onerror = () => res(null); fr.readAsDataURL(f); });
      const r = data && E.native ? await E.call("EditorSaveImage", data, f.name || "picture") : null;
      if (r && r.path) { out.push(r.path); notePicked("image", r.path); }
      else E.toast("Can't add that picture", (r && r.error) || f.name || "");
    }
    return out;
  };
  /** Ctrl+V / "Paste image": the clipboard's picture (or copied picture files) as stickers at the playhead
   *  (a full-frame photo when no video is there). */
  E.pasteImage = async (t) => {
    if (!E.P) return;
    if (!E.native) { E.toast("Paste", "Needs the app"); return; }
    const r = await E.call("EditorPasteImage");
    const paths = (r && r.paths) || [];
    if (!paths.length) { E.toast("Nothing to paste", (r && r.error) || "Copy a picture (or a picture file) first, then press Ctrl+V."); return; }
    let at = E.snapFrame(t != null ? t : pv.now());
    for (const p of paths) {
      notePicked("image", p);
      const a = await E.addMedia({ kind: "image", path: p }, at);
      if (a && a.ok) at += a.addedDur || 5;
    }
    renderBin();
  };
  /** "Add photo…" from a menu / the track footer: the picker, then at the playhead (or t). */
  E.pickPhoto = (t) => {
    if (!E.native) { E.toast("Media", "Needs the app"); return; }
    _pickAt = t != null ? t : null;
    E.bridge().EditorPickMedia("image");
  };
  function pickAt(e) {
    const r = stageRect(); if (!r) return null;
    const x = (e.clientX - r.left) / r.width, y = (e.clientY - r.top) / r.height;
    const list = pv.activeVisuals(pv.now(), E.variant).slice().reverse();
    for (const it of list) {
      const g = liveGeom(it); if (g.hidden) continue;
      const b = g.auto ? { x: 0, y: 0, w: 1, h: 1 } : g.box;
      if (x >= b.x && x <= b.x + b.w && y >= b.y && y <= b.y + b.h) {
        const tr = E.track(it.track); if (tr && tr.locked) continue;
        return it;
      }
    }
    return null;
  }
  function stageDown(e) {
    if (e.button !== 0) return;
    const ov = $("#edOv"), r = stageRect(); if (!r) return;
    const W = r.width, H = r.height;
    const handle = e.target.closest(".ed-h"), onBox = e.target.closest(".ed-box");
    let it = selOne();
    if (!handle && !onBox) {
      it = pickAt(e);
      if (!it) { E.sel.clear(); E.emitSel(); return; }
      if (!E.sel.has(it.id) || E.sel.size > 1) { E.sel = new Set([it.id]); E.emitSel(); }
    }
    if (!it || pv.playing) return;
    const g = liveGeom(it);
    const crop = ui.crop && hasPicture(it);
    // Ctrl+drag on a picture: move the picture inside its box (pan the crop); the box stays put
    const panView = !handle && !crop && !g.auto && (e.ctrlKey || e.metaKey) && hasPicture(it);
    const mode = handle ? handle.dataset.h : panView ? "view" : "move";
    const lt = Math.max(0, Math.min(it.dur, pv.now() - it.start));
    const d = {
      it, mode, crop, sx: e.clientX, sy: e.clientY, W, H, lt,
      box: { ...g.box }, cropR: { ...g.crop }, auto: g.auto, full: ov._full,
      aspect: (g.box.w * W) / Math.max(1, g.box.h * H),
      cropAspect: cropAspectValue(it),
    };
    if (panView) {
      d.view = viewCrop(it, g, W, H);
      if (d.view.c.w > 0.999 && d.view.c.h > 0.999) flashViewHint("Scroll to zoom in first");
    }
    ov.setPointerCapture(e.pointerId);
    const move = (ev) => stageMove(d, ev);
    const up = (ev) => { ov.removeEventListener("pointermove", move); ov.removeEventListener("pointerup", up); ov.removeEventListener("pointercancel", up); try { ov.releasePointerCapture(e.pointerId); } catch {} stageUp(d, ev); };
    ov.addEventListener("pointermove", move); ov.addEventListener("pointerup", up); ov.addEventListener("pointercancel", up);
  }
  function cropAspectValue(it) {
    const a = ui.cropAspect; if (a === "free") return 0;
    if (a === "canvas") { const c = E.canvasSize(); return c.w / c.h; }
    const [x, y] = a.split(":").map(Number); return x / y;
  }
  /** Snap candidates in normalized x / y: canvas edges, centre, thirds, other visible items' edges + centres. */
  function guideLines(self) {
    const xs = [0, 1 / 3, 0.5, 2 / 3, 1], ys = [0, 1 / 3, 0.5, 2 / 3, 1];
    for (const o of pv.activeVisuals(pv.now(), E.variant)) {
      if (o === self) continue;
      const g = liveGeom(o); if (g.auto || E.isFull(g.box)) continue;
      xs.push(g.box.x, g.box.x + g.box.w, g.box.x + g.box.w / 2); ys.push(g.box.y, g.box.y + g.box.h, g.box.y + g.box.h / 2);
    }
    return { xs, ys };
  }
  function snap1(vals, cands, thrN) {
    let best = null;
    for (const v of vals) for (const c of cands) { const d = c - v; if (Math.abs(d) <= thrN && (!best || Math.abs(d) < Math.abs(best.d))) best = { d, c }; }
    return best;
  }
  function stageMove(d, e) {
    const dx = (e.clientX - d.sx) / d.W, dy = (e.clientY - d.sy) / d.H;
    if (!d.moved && Math.abs(e.clientX - d.sx) + Math.abs(e.clientY - d.sy) < 3) return;
    d.moved = true;
    const it = d.it, alt = e.altKey, shift = e.shiftKey;
    const lines = [];
    if (d.mode === "view") {
      const v = d.view, c = v.c;
      if (c.w > 0.999 && c.h > 0.999) return;   // the whole picture shows: nothing to move (the hint says scroll first)
      const nx = Math.max(0, Math.min(1 - c.w, c.x - (e.clientX - d.sx) / v.pw * c.w)), ny = Math.max(0, Math.min(1 - c.h, c.y - (e.clientY - d.sy) / v.ph * c.h));
      const cr = { x: r4(nx), y: r4(ny), w: r4(c.w), h: r4(c.h) };
      d.result = { kind: "view", crop: cr };
      setLocal(it, "crop", cr, d.lt);
      pv.invalidate(); renderOverlay(); return;
    }
    if (d.auto) {
      // phone: pan the cover crop window across the source
      const cr = phoneCoverCrop(it, d.cropR);
      const nx = Math.max(0, Math.min(1 - cr.w, cr.x - dx * cr.w)), ny = Math.max(0, Math.min(1 - cr.h, cr.y - dy * cr.h));
      d.result = { kind: "phonecrop", crop: { x: r4(nx), y: r4(ny), w: r4(cr.w), h: r4(cr.h) } };
      it.variants = Object.assign({}, it.variants, { phone: Object.assign({}, (it.variants || {}).phone, { box: { x: 0, y: 0, w: 1, h: 1 }, crop: d.result.crop, fit: "cover" }) });
      pv.invalidate(); renderOverlay(); return;
    }
    if (d.crop) {
      const full = d.full; if (!full) return;
      const fx = (e.clientX - d.sx) / full.w, fy = (e.clientY - d.sy) / full.h;
      let c = { ...d.cropR };
      if (d.mode === "move") { c.x = Math.max(0, Math.min(1 - c.w, c.x + fx)); c.y = Math.max(0, Math.min(1 - c.h, c.y + fy)); }
      else {
        if (d.mode.includes("w")) { const nx = Math.max(0, Math.min(c.x + c.w - 0.02, c.x + fx)); c.w += c.x - nx; c.x = nx; }
        if (d.mode.includes("e")) c.w = Math.max(0.02, Math.min(1 - c.x, c.w + fx));
        if (d.mode.includes("n")) { const ny = Math.max(0, Math.min(c.y + c.h - 0.02, c.y + fy)); c.h += c.y - ny; c.y = ny; }
        if (d.mode.includes("s")) c.h = Math.max(0.02, Math.min(1 - c.y, c.h + fy));
        const want = d.cropAspect || (shift ? (d.cropR.w * full.w) / (d.cropR.h * full.h) : 0);
        if (want) {   // keep the crop's PIXEL aspect
          const srcA = full.w / full.h;
          if (d.mode === "n" || d.mode === "s") c.w = Math.min(1 - c.x, c.h * want / srcA); else c.h = Math.min(1 - c.y, c.w * srcA / want);
          if (d.mode.includes("n")) c.y = Math.max(0, d.cropR.y + d.cropR.h - c.h);
          if (d.mode.includes("w")) c.x = Math.max(0, d.cropR.x + d.cropR.w - c.w);
        }
      }
      c = { x: r4(c.x), y: r4(c.y), w: r4(c.w), h: r4(c.h) };
      d.result = { kind: "crop", crop: c };
      setLocal(it, "crop", c, d.lt);
      pv.invalidate(); renderOverlay(); return;
    }
    let b = { ...d.box };
    const thr = 7 / d.W, thrY = 7 / d.H;
    const G = alt ? { xs: [], ys: [] } : guideLines(it);
    if (d.mode === "move") {
      b.x += dx; b.y += dy;
      const sx = snap1([b.x, b.x + b.w / 2, b.x + b.w], G.xs, thr), sy = snap1([b.y, b.y + b.h / 2, b.y + b.h], G.ys, thrY);
      if (sx) { b.x += sx.d; lines.push({ x: sx.c }); }
      if (sy) { b.y += sy.d; lines.push({ y: sy.c }); }
    } else {
      const m = d.mode;
      let x1 = b.x, y1 = b.y, x2 = b.x + b.w, y2 = b.y + b.h;
      if (m.includes("w")) x1 += dx; if (m.includes("e")) x2 += dx; if (m.includes("n")) y1 += dy; if (m.includes("s")) y2 += dy;
      const sx = snap1([m.includes("w") ? x1 : m.includes("e") ? x2 : NaN].filter(v => !isNaN(v)), G.xs, thr);
      if (sx) { if (m.includes("w")) x1 += sx.d; else x2 += sx.d; lines.push({ x: sx.c }); }
      const sy = snap1([m.includes("n") ? y1 : m.includes("s") ? y2 : NaN].filter(v => !isNaN(v)), G.ys, thrY);
      if (sy) { if (m.includes("n")) y1 += sy.d; else y2 += sy.d; lines.push({ y: sy.c }); }
      const minW = 0.02;
      if (x2 - x1 < minW) { if (m.includes("w")) x1 = x2 - minW; else x2 = x1 + minW; }
      if (y2 - y1 < minW) { if (m.includes("n")) y1 = y2 - minW; else y2 = y1 + minW; }
      b = { x: x1, y: y1, w: x2 - x1, h: y2 - y1 };
      // Shift (or a corner on a picture): keep the aspect
      if (shift && m.length === 2) {
        const a = d.aspect * d.H / d.W;   // normalized aspect
        if (Math.abs(b.w / a - b.h) > 1e-6) {
          const h = b.w / a;
          if (m.includes("n")) b.y = b.y + b.h - h;
          b.h = h;
        }
      }
    }
    b = { x: r4(b.x), y: r4(b.y), w: r4(b.w), h: r4(b.h) };
    d.result = { kind: "box", box: b };
    setLocal(it, "box", b, d.lt);
    _guideLines = lines;
    pv.invalidate(); renderOverlay(); drawGuides(lines);
  }
  const r4 = (v) => Math.round(v * 10000) / 10000;
  // Phone preview: scroll over a full-frame clip zooms its 9:16 crop window around the mouse (so a corner can fill the
  // frame), within the clip. One gesture = one undo step ("Zoom phone crop"), committed 350 ms after the last tick.
  let _pz = null;
  function phoneZoom(e) {
    if (pv.playing || e.ctrlKey || e.metaKey || ui.crop) return;
    const it = selOne(); if (!it || !E.isVisual(it) || E.isCaption(it) || !itemVisibleNow(it)) return;
    const g = liveGeom(it);
    if (E.variant !== "phone" || g.auto !== "cover") { boxZoom(e, it, g); return; }
    const r = stageRect(); if (!r) return;
    e.preventDefault();
    const cur = phoneCoverCrop(it), max = phoneCoverCrop({ ...it, variants: null });
    const f = Math.pow(1.0015, e.deltaY);   // trackpads send small deltas, wheels ~100 per notch (≈ 16%)
    const nw = Math.max(max.w * 0.12, Math.min(max.w, cur.w * f)), nh = nw * (cur.h / cur.w);
    const fx = Math.max(0, Math.min(1, (e.clientX - r.left) / r.width)), fy = Math.max(0, Math.min(1, (e.clientY - r.top) / r.height));
    const px = cur.x + fx * cur.w, py = cur.y + fy * cur.h;   // the source point under the mouse stays put
    const crop = { x: r4(Math.max(0, Math.min(1 - nw, px - fx * nw))), y: r4(Math.max(0, Math.min(1 - nh, py - fy * nh))), w: r4(nw), h: r4(nh) };
    it.variants = Object.assign({}, it.variants, { phone: Object.assign({}, (it.variants || {}).phone, { box: { x: 0, y: 0, w: 1, h: 1 }, crop, fit: "cover" }) });
    pv.invalidate(); renderOverlay();
    clearTimeout(_pz); const id = it.id;
    _pz = setTimeout(() => { _pz = null; E.apply({ op: "update_item", id, set: { variants: { phone: { box: { x: 0, y: 0, w: 1, h: 1 }, crop, fit: "cover" } } } }, "Zoom phone crop"); }, 350);
  }
  // Scroll over the selected picture (either preview): zoom the picture inside its box around the mouse; the box
  // stays put. Same one-undo-step rule as the phone crop zoom.
  let _bz = null;
  function boxZoom(e, it, g) {
    if (!hasPicture(it) || g.auto) return;
    const r = stageRect(); if (!r) return;
    const W = r.width, H = r.height;
    const bx = g.box.x * W, by = g.box.y * H, bw = g.box.w * W, bh = g.box.h * H;
    const mx = e.clientX - r.left, my = e.clientY - r.top;
    if (mx < bx || mx > bx + bw || my < by || my > by + bh) return;   // only over the picture's box
    e.preventDefault();
    const v = viewCrop(it, g, W, H), cur = v.c;
    // zoom limits: never past the whole source (keeping the crop's shape), at most ~8x in
    const maxF = Math.min(1 / cur.w, 1 / cur.h);
    let f = Math.pow(1.0015, e.deltaY); f = Math.min(f, maxF);
    let nw = cur.w * f, nh = cur.h * f;
    const minW = Math.max(0.02, (cur.w * maxF) * 0.12); if (nw < minW) { nh *= minW / nw; nw = minW; }
    // the source point under the mouse stays put (inside the drawn picture)
    const ox = bx + (bw - v.pw) / 2, oy = by + (bh - v.ph) / 2;
    const fx = Math.max(0, Math.min(1, (mx - ox) / v.pw)), fy = Math.max(0, Math.min(1, (my - oy) / v.ph));
    const px = cur.x + fx * cur.w, py = cur.y + fy * cur.h;
    const crop = { x: r4(Math.max(0, Math.min(1 - nw, px - fx * nw))), y: r4(Math.max(0, Math.min(1 - nh, py - fy * nh))), w: r4(Math.min(1, nw)), h: r4(Math.min(1, nh)) };
    const lt = Math.max(0, Math.min(it.dur, pv.now() - it.start));
    setLocal(it, "crop", crop, lt);
    pv.invalidate(); renderOverlay();
    clearTimeout(_bz); const id = it.id;
    _bz = setTimeout(() => { _bz = null; const cur = E.item(id); if (cur) commitGeom(cur, "crop", crop, lt, "Zoom picture"); }, 350);
  }
  function phoneCoverCrop(it, cur) {
    const ph = E.canvasSize("phone"), sw = +it.srcW || 16, sh = +it.srcH || 9;
    const ov = it.variants && it.variants.phone;
    if (ov && ov.crop) return { ...ov.crop };
    const want = ph.w / ph.h, src = sw / sh;
    let w = 1, h = 1; if (src > want) w = want / src; else h = src / want;
    return { x: (1 - w) / 2, y: (1 - h) / 2, w, h };
  }
  /** Live (uncommitted) edit of box / crop for the current variant / keyframes. */
  function setLocal(it, prop, v, lt) {
    if (E.variant !== "main") {
      it.variants = Object.assign({}, it.variants); it.variants[E.variant] = Object.assign({}, it.variants[E.variant], { [prop]: v });
      return;
    }
    if (it.kf && it.kf[prop] && it.kf[prop].length) {
      it.kf = Object.assign({}, it.kf);
      const arr = it.kf[prop].filter(k => Math.abs(k.t - lt) > 0.0005).concat([Object.assign({ t: lt, ease: ui.kfEase }, v)]).sort((a, b) => a.t - b.t);
      it.kf[prop] = arr;
    } else it[prop] = v;
  }
  function commitGeom(it, prop, v, lt, label) {
    if (E.variant !== "main") return E.apply({ op: "update_item", id: it.id, set: { variants: { [E.variant]: { [prop]: v } } } }, label || (prop === "crop" ? "Phone crop" : "Phone layout"));
    if (it.kf && it.kf[prop] && it.kf[prop].length) return E.apply({ op: "set_keyframe", id: it.id, prop, t: lt, value: v, ease: ui.kfEase }, label || "Keyframe");
    return E.apply({ op: "update_item", id: it.id, set: { [prop]: v } }, label || (prop === "crop" ? "Crop" : prop === "box" ? "Move / resize" : "Edit"));
  }
  const hasPicture = (it) => { const k = E.kind(it); return k === "video" || k === "image"; };
  /** The part of the source the box really shows, as a crop: with fit "cover" the crop is cut to the box's shape
   *  (the same picture, but now it can move). pw / ph = on-screen size of the drawn picture, for pixel -> crop maths. */
  function viewCrop(it, g, W, H) {
    const bw = g.box.w * W, bh = g.box.h * H, sw = +it.srcW || 16, sh = +it.srcH || 9;
    let c = { ...g.crop };
    const ca = (c.w * sw) / Math.max(1e-6, c.h * sh), ba = bw / Math.max(1e-6, bh);
    let pw = bw, ph = bh;
    if (g.fit === "cover") {
      if (ca > ba) { const nw = c.w * ba / ca; c.x += (c.w - nw) / 2; c.w = nw; } else { const nh = c.h * ca / ba; c.y += (c.h - nh) / 2; c.h = nh; }
    } else if (g.fit !== "fill") {   // contain: the picture is letterboxed inside the box
      if (ca > ba) ph = bw / ca; else pw = bh * ca;
    }
    return { c, pw, ph, cover: g.fit === "cover", sa: sw / sh };
  }
  let _viewHint = "", _viewHintT = 0;
  function flashViewHint(text) {
    _viewHint = text; renderOverlay();
    const b = $("#edOv .ed-box"); if (b && !b.querySelector(".ed-box-hint-warn")) E.toast(text);   // a box too small for the hint
    clearTimeout(_viewHintT); _viewHintT = setTimeout(() => { _viewHint = ""; renderOverlay(); }, 1800);
  }
  E.viewHint = () => _viewHint;
  async function stageUp(d) {
    drawGuides([]);
    if (!d.moved || !d.result) return;
    const it = d.it;
    if (d.result.kind === "phonecrop") { await E.apply({ op: "update_item", id: it.id, set: { variants: { phone: { box: { x: 0, y: 0, w: 1, h: 1 }, crop: d.result.crop, fit: "cover" } } } }, "Phone crop"); return; }
    if (d.result.kind === "view") { await commitGeom(it, "crop", d.result.crop, d.lt, "Move picture"); return; }
    await commitGeom(it, d.result.kind === "crop" ? "crop" : "box", d.result.kind === "crop" ? d.result.crop : d.result.box, d.lt);
  }
  let _guideLines = [];
  function drawGuides(lines) {
    _guideLines = lines;
    const g = $("#edOv .ed-guides"); if (!g) return;
    g.innerHTML = lines.map(l => l.x != null ? `<div class="ed-guide v" style="left:${(l.x * 100).toFixed(3)}%"></div>` : `<div class="ed-guide h" style="top:${(l.y * 100).toFixed(3)}%"></div>`).join("");
  }
  function layout(preset) {
    const ids = selItems().filter(E.isVisual).map(i => i.id); if (!ids.length) return;
    E.apply({ op: "layout", ids, preset, variant: E.variant === "main" ? undefined : E.variant }, "Layout");
  }
  function setVariant(v) {
    if (v === "phone" && !E.hasPhone()) {
      E.apply({ op: "set_project", set: { output: { variants: ((E.P.output && E.P.output.variants) || []).concat([{ name: "phone", canvas: { w: 1080, h: 1920 } }]) } } }, "Add phone version").then(() => setVariant("phone"));
      return;
    }
    E.variant = v;
    $$(".ed-variant .seg-btn").forEach(b => b.classList.toggle("on", b.dataset.v === v));
    $("#edStage").classList.toggle("phone", v === "phone");
    fitStage(); pv.invalidate(); renderInspector(); persistUi(); paintTools();
  }
  E.setVariant = setVariant;

  // ── transport ──
  function wireTransport() {
    $$("[data-tp]").forEach(b => b.addEventListener("click", () => transport(b.dataset.tp)));
    $("#edVariant").addEventListener("click", (e) => { const b = e.target.closest("[data-v]"); if (b) setVariant(b.dataset.v); });
    const vol = $("#edVol"); vol.value = ui.vol; vol.addEventListener("input", () => { ui.vol = +vol.value; pv.setVolume(ui.vol); saveUi(); if (SC) SC.paintRangeFills(vol.parentNode); });
    if (SC) SC.paintRangeFills(vol.parentNode);
    $("#edPrevRender").addEventListener("click", renderPreviewClip);
    $("#edMore").addEventListener("click", (e) => {
      const r = e.currentTarget.getBoundingClientRect();
      E.menu(r.left, r.bottom + 4, [
        [(ui.proxy ? "✓ " : "") + "Smooth playback (preview copies of clips)", () => { ui.proxy = !ui.proxy; pv.proxy = ui.proxy; saveUi(); pv.release(); prepareMedia(); pv.invalidate(); }],
        [(pv.quality < 1 ? "✓ " : "") + "Half-resolution preview (faster)", () => { pv.quality = pv.quality < 1 ? 1 : 0.5; fitStage(); }],
        [(ui.grid ? "✓ " : "") + "Safe area and grid  (G)", toggleGrid],
        ["Keyboard shortcuts  (?)", showShortcuts],
      ]);
    });
    const play = $('[data-tp="play"]');
    const paint = () => { play.innerHTML = pv.playing ? svg('<rect x="6" y="5" width="4" height="14" rx="1" fill="currentColor"/><rect x="14" y="5" width="4" height="14" rx="1" fill="currentColor"/>') : svg('<path d="M7 5l12 7-12 7z" fill="currentColor"/>'); play.classList.toggle("on", pv.playing); };
    E.emitStatus = () => { paint(); paintFsPlay(); renderOverlay(); if (!pv.playing) { refreshInspectorValues(); persistUi(); } };
    paint();
  }
  function transport(k, shift) {
    const f = E.frame();
    switch (k) {
      case "play": pv.toggle(); break;
      case "start": pv.seek(0); tl.reveal(0); break;
      case "end": pv.seek(E.duration()); tl.reveal(E.duration()); break;
      case "prev": pv.pause(); pv.seek(E.snapFrame(Math.max(0, pv.now() - (shift ? 1 : f)))); tl.reveal(E.t); break;
      case "next": pv.pause(); pv.seek(E.snapFrame(pv.now() + (shift ? 1 : f))); tl.reveal(E.t); break;
    }
  }
  // ── fullscreen preview: the stage alone fills the screen (the window covers the monitor, MainForm.Fullscreen.cs);
  // a small transport fades in on mouse move and hides after 2 s of stillness, with the cursor ──
  const FS_HIDE_MS = 2000;
  let _fsHideT = 0, _fsScrub = null;
  function isFs() { const st = $("#edStage"); return !!st && document.fullscreenElement === st; }
  E.isFullscreen = isFs;
  function toggleFs(on) {
    const st = $("#edStage"); if (!st) return Promise.resolve();
    on = on == null ? !isFs() : !!on;
    if (on === isFs()) return Promise.resolve();
    if (on) { closeMenu(); return st.requestFullscreen({ navigationUI: "hide" }).catch(() => {}); }
    return document.exitFullscreen().catch(() => {});
  }
  E.toggleFullscreen = toggleFs;
  function fsShow() {
    const st = $("#edStage"); if (!isFs()) return;
    st.classList.add("fs-show");
    clearTimeout(_fsHideT);
    _fsHideT = setTimeout(fsMaybeHide, FS_HIDE_MS);
  }
  function fsMaybeHide() {
    const st = $("#edStage"), bar = $("#edFsBar"); if (!st) return;
    // stays while the pointer rests on the bar or drags the scrub bar
    if (_fsScrub || (bar && bar.matches(":hover"))) { _fsHideT = setTimeout(fsMaybeHide, FS_HIDE_MS); return; }
    st.classList.remove("fs-show");
  }
  function paintFsTime(T) {
    const d = E.duration(), f = d > 0 ? Math.max(0, Math.min(1, T / d)) : 0;
    const t = $("#edFsTime"), fill = $("#edFsFill"), knob = $("#edFsKnob"), sc = $("#edFsScrub");
    if (t) t.textContent = E.fmtFine(T);
    if (fill) fill.style.width = (f * 100) + "%";
    if (knob) knob.style.left = (f * 100) + "%";
    if (sc) sc.setAttribute("aria-valuenow", T.toFixed(2));
  }
  function paintFsPlay() {
    const b = $("#edFsPlay"); if (!b) return;
    b.innerHTML = pv.playing ? svg('<rect x="6" y="5" width="4" height="14" rx="1" fill="currentColor"/><rect x="14" y="5" width="4" height="14" rx="1" fill="currentColor"/>') : svg('<path d="M7 5l12 7-12 7z" fill="currentColor"/>');
    b.classList.toggle("on", pv.playing);
  }
  /** How much bigger the fullscreen transport is drawn on a big screen (by its height in device pixels): 1 up to
   * 1080p, 1.6 at 1440p, 2 at 2160p (4K), at most 2.4; divided by the Windows scale already applied, never below 1. */
  function fsScale(screenH, scale) {
    const dpr = scale || window.devicePixelRatio || 1, h = Math.round((screenH || screen.height || innerHeight) * dpr);
    const k = h <= 1080 ? 1 : h <= 1440 ? 1 + 0.6 * (h - 1080) / 360 : Math.min(2.4, 1.6 + 0.4 * (h - 1440) / 720);
    return Math.max(1, k / dpr);
  }
  E.fsScale = fsScale;
  function applyFsScale() { const bar = $("#edFsBar"); if (bar) bar.style.setProperty("--fs-k", fsScale().toFixed(3)); }
  function wireFullscreen() {
    const st = $("#edStage"), bar = $("#edFsBar");
    window.addEventListener("resize", () => { if (isFs()) applyFsScale(); });
    $("#edFsBtn").addEventListener("click", () => toggleFs(true));
    $("#edFsExit").addEventListener("click", () => toggleFs(false));
    $("#edFsPlay").addEventListener("click", () => pv.toggle());
    $("#edFsVariant").addEventListener("click", (e) => { const b = e.target.closest("[data-v]"); if (b) setVariant(b.dataset.v); });
    const vol = $("#edFsVol");
    vol.addEventListener("input", () => { ui.vol = +vol.value; pv.setVolume(ui.vol); saveUi(); const m = $("#edVol"); if (m) m.value = ui.vol; if (SC) { SC.paintRangeFills(vol.parentNode); SC.paintRangeFills(m.parentNode); } });
    // the scrub bar: click or drag to move the playhead (playback keeps going from the new place)
    const sc = $("#edFsScrub");
    const at = (e) => { const r = sc.getBoundingClientRect(); return Math.max(0, Math.min(1, (e.clientX - r.left) / Math.max(1, r.width))) * E.duration(); };
    sc.addEventListener("pointerdown", (e) => {
      if (e.button !== 0) return;
      e.preventDefault(); sc.setPointerCapture(e.pointerId);
      _fsScrub = { id: e.pointerId };
      pv.seek(E.snapFrame(at(e))); paintFsTime(E.t);
    });
    sc.addEventListener("pointermove", (e) => { if (_fsScrub && _fsScrub.id === e.pointerId) { pv.seek(E.snapFrame(at(e))); paintFsTime(E.t); } });
    const end = (e) => { if (_fsScrub && _fsScrub.id === e.pointerId) { _fsScrub = null; tl.reveal(E.t); fsShow(); } };
    sc.addEventListener("pointerup", end); sc.addEventListener("pointercancel", end);
    st.addEventListener("pointermove", () => { if (isFs()) fsShow(); });
    st.addEventListener("pointerdown", () => { if (isFs()) fsShow(); });
    bar.addEventListener("dblclick", (e) => e.stopPropagation());
    document.addEventListener("fullscreenchange", () => {
      const on = isFs();
      st.classList.toggle("fs", on);
      pv.setFullscreen(on);
      if (on) {
        applyFsScale();
        vol.value = ui.vol; if (SC) SC.paintRangeFills(vol.parentNode);
        updateDur(); paintFsTime(pv.now()); paintFsPlay(); fsShow();
      } else { clearTimeout(_fsHideT); st.classList.remove("fs-show"); _fsScrub = null; }
      fitStage(); renderOverlay(); pv.invalidate();
    });
  }
  function editPoints() {
    const s = new Set([0]); for (const it of E.items()) { s.add(it.start); s.add(E.end(it)); } for (const m of E.P.markers || []) s.add(m.t);
    return [...s].sort((a, b) => a - b);
  }
  let _meterT = 0;
  function meterLoop() {
    requestAnimationFrame(meterLoop);
    if (!visible || !pv.playing) { if (_meterT) { _meterT = 0; paintMeter(null); } return; }
    const now = performance.now(); if (now - _meterT < 100) return; _meterT = now;
    paintMeter(pv.loudness());
  }
  function paintMeter(l) {
    const fill = $("#edMeterFill"), txt = $("#edMeterTxt"), tgt = $("#edMeterTgt"); if (!fill) return;
    const lo = E.P && E.P.output && E.P.output.loudness, target = lo && lo.on ? (+lo.lufs || -14) : null;
    const pct = (v) => Math.max(0, Math.min(100, (v + 40) / 40 * 100));   // -40 .. 0 LUFS
    if (tgt) { tgt.hidden = target == null; if (target != null) tgt.style.left = pct(target) + "%"; }
    if (!l) { fill.style.width = "0%"; txt.textContent = "-- LUFS"; fill.className = "ed-meter-fill"; return; }
    fill.style.width = pct(l.m) + "%";
    txt.textContent = (l.s > -69 ? l.s.toFixed(1) : "--") + " LUFS";
    fill.className = "ed-meter-fill" + (l.m > -6 ? " hot" : target != null && Math.abs(l.s - target) <= 2 ? " ok" : "");
  }
  /** A drag on a splitter: rAF-batched moves (one layout per frame), capture, a "dragging" class while it lasts. */
  function dragSplitter(sp, e, onMove, onEnd) {
    if (e.button !== 0) return;
    e.preventDefault();
    sp.setPointerCapture(e.pointerId);
    sp.classList.add("drag"); document.body.classList.add(sp.classList.contains("ed-split") ? "ed-resizing-row" : "ed-resizing-col");
    let last = null, raf = 0;
    const flush = () => { raf = 0; if (last) onMove(last); };
    const move = (ev) => { last = ev; if (!raf) raf = requestAnimationFrame(flush); };
    const up = () => {
      sp.removeEventListener("pointermove", move); sp.removeEventListener("pointerup", up); sp.removeEventListener("pointercancel", up);
      if (raf) { cancelAnimationFrame(raf); flush(); }
      sp.classList.remove("drag"); document.body.classList.remove("ed-resizing-row", "ed-resizing-col");
      onEnd && onEnd();
    };
    sp.addEventListener("pointermove", move); sp.addEventListener("pointerup", up); sp.addEventListener("pointercancel", up);
  }
  function tlMax() { const root = $(".ed-root"), top = $("#edTop"); return Math.max(PANEL.tl.min, (root ? root.clientHeight : innerHeight) - (top ? top.offsetHeight : 52) - 230); }
  function setTlH(h) { ui.tlH = Math.round(clampN(h, PANEL.tl.min, tlMax())); const el = $("#edTl"); if (el) el.style.height = ui.tlH + "px"; }
  function wireSplit() {
    const sp = $("#edSplit");
    sp.addEventListener("pointerdown", (e) => {
      const y0 = e.clientY, h0 = $("#edTl").getBoundingClientRect().height;
      dragSplitter(sp, e, (ev) => setTlH(h0 - (ev.clientY - y0)), saveUi);
    });
    sp.addEventListener("dblclick", () => { setTlH(PANEL.tl.def); saveUi(); });
  }
  E.setTimelineHeight = (h) => { setTlH(h); saveUi(); };
  // ── side panels: drag their inner edges; the preview takes what is left (never under PREVIEW_MIN) ──
  const SPLIT_W = 6;
  /** Widths actually used: the saved ones, shrunk (down to their minimums) when the window can't fit them + the preview. */
  function panelWidths() {
    const body = $("#edBody"); const W = body ? body.clientWidth : innerWidth;
    let b = ui.binW, i = ui.inspW;
    const room = W - 2 * SPLIT_W - PREVIEW_MIN;
    if (b + i > room) {
      const over = b + i - room, sb = b - PANEL.bin.min, si = i - PANEL.insp.min;
      const tot = Math.max(1, sb + si);
      b = Math.max(PANEL.bin.min, b - over * sb / tot); i = Math.max(PANEL.insp.min, i - over * si / tot);
    }
    return { bin: Math.round(b), insp: Math.round(i), W };
  }
  function applyPanels() {
    const body = $("#edBody"); if (!body) return;
    const w = panelWidths();
    const bv = w.bin + "px", iv = w.insp + "px";
    if (body.style.getPropertyValue("--bin-w") !== bv) body.style.setProperty("--bin-w", bv);
    if (body.style.getPropertyValue("--insp-w") !== iv) body.style.setProperty("--insp-w", iv);
    const insp = $("#edInsp"); if (insp) insp.classList.toggle("narrow", w.insp < 300);
  }
  E.setPanelWidths = (bin, insp) => { if (bin != null) ui.binW = clampN(+bin, PANEL.bin.min, PANEL.bin.max); if (insp != null) ui.inspW = clampN(+insp, PANEL.insp.min, PANEL.insp.max); applyPanels(); saveUi(); return panelWidths(); };
  E.panelWidths = panelWidths;
  function wirePanels() {
    for (const sp of $$(".ed-vsplit")) {
      const side = sp.dataset.side;
      sp.addEventListener("pointerdown", (e) => {
        const x0 = e.clientX, w0 = panelWidths()[side];
        const other = side === "bin" ? panelWidths().insp : panelWidths().bin;
        dragSplitter(sp, e, (ev) => {
          const dx = ev.clientX - x0;
          const W = $("#edBody").clientWidth;
          const cap = Math.min(PANEL[side].max, W - 2 * SPLIT_W - PREVIEW_MIN - other);
          const v = Math.round(clampN(w0 + (side === "bin" ? dx : -dx), PANEL[side].min, Math.max(PANEL[side].min, cap)));
          if (side === "bin") ui.binW = v; else ui.inspW = v;
          applyPanels();
        }, saveUi);
      });
      sp.addEventListener("dblclick", () => { if (side === "bin") ui.binW = PANEL.bin.def; else ui.inspW = PANEL.insp.def; applyPanels(); saveUi(); });
    }
    new ResizeObserver(() => applyPanels()).observe($("#edBody"));
    applyPanels();
    paintGrid();
  }

  // ── preview copies: a quiet note on the stage while they build ──
  function paintProxyNote() {
    const st = $("#edStage"); if (!st) return;
    const list = ui.proxy ? pv.proxyBuilding().filter(b => E.items().some(i => i.src === b.path)) : [];
    let n = $("#edProxyNote");
    if (!list.length) { if (n) n.classList.remove("on"); return; }
    if (!n) { n = document.createElement("div"); n.id = "edProxyNote"; n.className = "ed-proxy-note"; n.setAttribute("role", "status"); st.appendChild(n); }
    const p = list.reduce((a, b) => a + b.p, 0) / list.length;
    n.innerHTML = `<span class="ed-spin" aria-hidden="true"></span><span>Building preview${list.length > 1 ? " copies (" + list.length + ")" : ""} · ${Math.floor(p * 100)}%</span>`;
    n.title = "Smooth-playback copies of your clips are being made. The originals play meanwhile; the export always uses the originals.";
    n.classList.add("on");
  }

  // ── render preview (exact, smooth) ──
  let _prevBusy = false;
  function renderPreviewClip() {
    if (!E.native) return;
    if (_prevBusy) { E.toast("Render preview", "Already rendering…"); return; }
    const sel = selItems();
    let t0, t1;
    if (sel.length) { t0 = Math.min(...sel.map(i => i.start)); t1 = Math.max(...sel.map(E.end)); }
    else { t0 = Math.max(0, pv.now() - 2); t1 = t0 + 10; }
    t1 = Math.min(t1, E.duration()); if (t1 - t0 > 30) t1 = t0 + 30;
    if (t1 - t0 < 0.2) { E.toast("Render preview", "Nothing to render here."); return; }
    _prevBusy = true; $("#edPrevRender").classList.add("busy");
    E.toast("Rendering preview…", E.fmt(t0) + " – " + E.fmt(t1) + " at 540p. It opens when it's ready.");
    E.bridge().EditorRenderPreview(t0, t1);
  }
  function onPreviewRendered(url, t0, t1) {
    _prevBusy = false; const b = $("#edPrevRender"); if (b) b.classList.remove("busy");
    if (!url) { E.toast("Render preview failed", "See the log for details."); return; }
    pv.pause();
    const ov = modal("Preview " + E.fmt(t0) + " – " + E.fmt(t1), `<video class="ed-prev-video" src="${esc(url)}" controls autoplay playsinline></video>`, [["Close", "primary", null]], "ed-prev-modal");
    const v = $("video", ov); v.volume = Math.max(0, Math.min(1, pv.volume)); v.muted = pv.volume <= 0;
  }

  // ── inspector ──
  let _inspSig = "", B = {};
  function renderInspector() {
    const box = $("#edInsp"); if (!box || !E.P) return;
    const sel = selItems(), it = sel.length === 1 ? sel[0] : null;
    const struct = inspStruct(sel);
    const sig = JSON.stringify(struct);
    if (sig === _inspSig && box.childElementCount) { refreshInspectorValues(); return; }
    // keep focus where the user is typing when the structure did not really change
    const focusKey = document.activeElement && box.contains(document.activeElement) ? document.activeElement.dataset.b : null;
    _inspSig = sig; B = {};
    let html = "";
    if (!sel.length) html = E.selMarker ? markerPanel() : projectPanel();
    else if (!it) html = multiPanel(sel);
    else if (E.isCaption(it)) html = captionPanel(it);
    else if (E.kind(it) === "audio") html = musicPanel(it);
    else html = visualPanel(it);
    box.innerHTML = html;
    wireInspector(box);
    refreshInspectorValues();
    if (focusKey) { const el = box.querySelector(`[data-b="${focusKey}"]`); if (el) el.focus(); }
    if (SC) SC.paintRangeFills(box);
  }
  function inspStruct(sel) {
    if (!sel.length) return { p: E.P.id, m: E.selMarker, phone: E.hasPhone(), loud: !!(E.P.output.loudness && E.P.output.loudness.on), markers: (E.P.markers || []).map(m => m.id + m.label + m.t), caps: E.tracks().filter(t => t.kind === "captions").map(t => t.id), v: E.variant };
    if (sel.length > 1) return { multi: sel.map(i => i.id) };
    const it = sel[0];
    return {
      id: it.id, k: E.kind(it), v: E.variant, crop: ui.crop, kf: it.kf ? Object.keys(it.kf).map(k => k + (it.kf[k] || []).length) : 0,
      ramp: it.ramp ? it.ramp.length : 0, trans: !!it.trans, phone: E.hasPhone(), pv: !!(it.variants && it.variants.phone), pair: !!it.phonePair,
      au: it.audio ? ["mic", "chat"].map(k => !!(it.audio[k] && it.audio[k].path)) : 0, duck: !!(it.duck && it.duck.on), ol: it.text ? [!!(it.text.outline || {}).on, !!(it.text.bg || {}).on, !!(it.text.shadow || {}).on] : 0,
      cs: it.__cap ? JSON.stringify(((E.track(it.__cap) || {}).style || {}).outline) + ((E.track(it.__cap) || {}).style || {}).bg?.on : 0,
      // effects pack: what changes which rows show
      fxs: [it.anim ? [!!it.anim.in, !!it.anim.out] : 0, (it.fx || []).map(f => f.type).join(), !!it.color, !!it.hold,
        it.shape ? [it.shape.kind, (it.shape.stroke || {}).on !== false, !!(it.shape.fill || {}).on, !!(it.shape.draw || {}).on] : 0,
        it.region ? it.region.mode : 0,
        it.text ? [!!it.text.sub, !!it.text.accent, it.text.counter ? [it.text.counter.on !== false, it.text.counter.mode, (it.text.counter.keys || []).length] : 0] : 0],
    };
  }
  // binding: key → {get, set(v, live)}
  function bind(key, get, set) { B[key] = { get, set }; return key; }
  const _secOpen = new Map();   // section id -> open, as the user left it (this session)
  const sec = (id, title, body, open) => `<details class="ed-sec" data-sec="${id}"${(_secOpen.has(id) ? _secOpen.get(id) : open !== false) ? " open" : ""}><summary>${esc(title)}</summary><div class="ed-sec-b">${body}</div></details>`;
  const row = (label, ctl, tip) => `<div class="ed-row"${tip ? ` title="${esc(tip)}"` : ""}><span class="ed-lbl">${esc(label)}</span><span class="ed-ctl">${ctl}</span></div>`;
  const num = (key, step, min, max, unit) => `<span class="ed-num"><input class="ed-in" type="number" data-b="${key}" step="${step || 0.01}"${min != null ? ` min="${min}"` : ""}${max != null ? ` max="${max}"` : ""}>${unit ? `<i>${unit}</i>` : ""}</span>`;
  const range = (key, min, max, step) => `<input type="range" class="ed-range" data-b="${key}" min="${min}" max="${max}" step="${step}">`;
  const toggle = (key, label) => `<button class="toggle" role="switch" aria-checked="false" data-b="${key}" aria-label="${esc(label || key)}"></button>`;
  const color = (key) => `<input type="color" class="ed-color" data-b="${key}">`;
  const select = (key, opts) => `<select class="ed-sel" data-b="${key}">${opts.map(o => `<option value="${esc(o[0])}">${esc(o[1])}</option>`).join("")}</select>`;
  /** An on/off chip (aria-pressed) — for short choices like B / I or Mic / Chat / Game. */
  const chip = (key, html, label) => `<button class="ed-chip" aria-pressed="false" data-b="${key}" title="${esc(label)}" aria-label="${esc(label)}">${html}</button>`;
  const segb = (key, opts) => `<div class="seg ed-seg" data-b="${key}">${opts.map(o => `<button class="seg-btn" data-v="${esc(o[0])}" title="${esc(o[2] || o[1])}">${o[1]}</button>`).join("")}</div>`;
  const upd = (id, set, label, merge) => E.apply({ op: "update_item", id, set }, label, merge);
  const mk = (id, k) => "ins:" + id + ":" + k;

  function projectPanel() {
    const P = E.P, c = P.canvas, lo = P.output.loudness || { on: true, lufs: -14 }, ph = (P.output.phone || {}).mode || "crop";
    bind("p.name", () => P.name, (v) => v && E.apply({ op: "set_project", set: { name: v } }, "Rename project"));
    bind("p.preset", () => c.preset, (v) => E.apply({ op: "set_canvas", preset: v }, "Canvas " + v));
    bind("p.w", () => c.w, (v) => E.apply({ op: "set_canvas", set: { w: +v } }, "Canvas size"));
    bind("p.h", () => c.h, (v) => E.apply({ op: "set_canvas", set: { h: +v } }, "Canvas size"));
    bind("p.fps", () => String(c.fps), (v) => E.apply({ op: "set_canvas", set: { fps: +v } }, "Frame rate"));
    bind("p.bg", () => c.bg || "#000000", (v, live) => E.apply({ op: "set_canvas", set: { bg: v } }, "Background", live ? "p.bg" : ""));
    bind("p.loud", () => !!lo.on, (v) => E.apply({ op: "set_project", set: { output: { loudness: { on: v, lufs: lo.lufs || -14 } } } }, v ? "Loudness on" : "Loudness off"));
    bind("p.lufs", () => String(lo.lufs || -14), (v) => E.apply({ op: "set_project", set: { output: { loudness: { on: true, lufs: +v } } } }, "Loudness target"));
    bind("p.phone", () => E.hasPhone(), (v) => {
      const vars = ((P.output && P.output.variants) || []).filter(x => x.name !== "phone");
      if (v) vars.push({ name: "phone", canvas: { w: 1080, h: 1920 } });
      E.apply({ op: "set_project", set: { output: { variants: vars } } }, v ? "Add phone version" : "Remove phone version");
      if (!v && E.variant === "phone") setVariant("main");
    });
    bind("p.phmode", () => ph, (v) => E.apply({ op: "set_project", set: { output: { phone: { mode: v } } } }, "Phone mode"));
    const markers = (P.markers || []).slice().sort((a, b) => a.t - b.t);
    return `<div class="ed-insp-h">Project</div>`
      + sec("canvas", "Canvas", row("Name", `<input class="ed-in" data-b="p.name" maxlength="80">`)
        + row("Shape", segb("p.preset", PRESETS.map(p => [p, p])))
        + row("Size", `${num("p.w", 2, 16, 8192)}<span class="ed-x">×</span>${num("p.h", 2, 16, 8192)}`, "Output size in pixels (the export can scale it down)")
        + row("Frame rate", select("p.fps", [["24", "24"], ["30", "30"], ["60", "60"], ["120", "120"], ["144", "144"]]))
        + row("Background", color("p.bg"), "Shown where nothing covers the canvas"))
      + sec("sound", "Sound", row("Loudness", toggle("p.loud", "Level the loudness"), "Levels the whole export to one loudness (like YouTube / Discord)")
        + row("Target", select("p.lufs", [["-14", "−14 LUFS · YouTube"], ["-16", "−16 LUFS · Podcasts"], ["-23", "−23 LUFS · TV"]]), "-14: YouTube, Spotify, Discord · -16: podcasts, Apple · -23: TV broadcast")
        + `<div class="ed-hint">The meter under the preview shows the loudness while playing.</div>`)
      + sec("phone", "Phone version (9:16)", row("Phone version", toggle("p.phone", "Make a phone version"), "Every export can also make a 9:16 copy for TikTok / Shorts")
        + (E.hasPhone() ? row("Wide clips", segb("p.phmode", [["crop", "Crop", "Crop each full-frame clip to 9:16 (drag in the phone preview to pan)"], ["blur", "Blur fill", "Fit the whole picture over a blurred copy of itself"]]), "How full-frame clips fill the 9:16 picture") : "")
        + `<div class="ed-hint">Switch the preview to <b>Phone</b> to place things for the phone version. A clip's right-click menu has <b>Phone layout from two crops</b> (e.g. game on top, facecam below).</div>`)
      + sec("markers", "Markers", (markers.length ? `<div class="ed-list">` + markers.map(m => `<div class="ed-li" data-mk="${esc(m.id)}"><span class="ed-dot" style="background:${esc(m.color || "#ffb030")}"></span><span class="ed-li-t">${E.fmt(m.t, true)}</span><span class="ed-li-n" title="${esc(m.label || "Marker")}">${esc(m.label || "Marker")}</span><button class="ed-mini" data-mk-edit="${esc(m.id)}">Edit</button></div>`).join("") + `</div>` : `<div class="ed-hint">Press <b>M</b> (or double-click the ruler) to drop a marker at the playhead. Clip bookmarks show as yellow dots on clips.</div>`), markers.length > 0)
      + sec("captions", "Captions", capGenHtml(true) + `<div class="ed-hint">Captions appear on their own track. Select a caption to edit its text, timing and style.</div>`, false)
      + sec("keys", "Shortcuts", shortcutsHtml(), false);
  }
  function markerPanel() {
    const m = (E.P.markers || []).find(x => x.id === E.selMarker); if (!m) return projectPanel();
    bind("m.label", () => m.label || "", (v) => E.apply({ op: "update_marker", id: m.id, set: { label: v } }, "Rename marker"));
    bind("m.t", () => r3(m.t), (v) => E.apply({ op: "update_marker", id: m.id, set: { t: +v } }, "Move marker"));
    bind("m.color", () => m.color || "#ffb030", (v) => E.apply({ op: "update_marker", id: m.id, set: { color: v } }, "Marker colour"));
    return `<div class="ed-insp-h">Marker</div>` + sec("m", "Marker", row("Label", `<input class="ed-in" data-b="m.label" maxlength="60">`) + row("Time", num("m.t", 0.01, 0, null, "s")) + row("Colour", color("m.color"))
      + `<div class="ed-btnrow"><button class="gal-btn" data-act="del-marker">Delete marker</button></div>`);
  }
  function multiPanel(sel) {
    const vis = sel.filter(E.isVisual).length;
    return `<div class="ed-insp-h">${sel.length} items</div>`
      + (vis >= 2 ? sec("lay", "Arrange", `<div class="ed-lay-grid">${[["side", "Side by side"], ["stack", "Stacked"], ["grid", "Grid 2×2"], ["full", "All full"]].map(([k, l]) => `<button class="ed-lay" data-layout="${k}" title="${l}">${layIcon(k)}<span>${l}</span></button>`).join("")}</div>`) : "")
      + `<div class="ed-btnrow"><button class="gal-btn" data-act="dup">Duplicate</button><button class="gal-btn" data-act="del">Delete</button></div>`;
  }
  function timingRows(it) {
    bind("start", () => r3(it.start), (v) => E.apply({ op: "move_item", id: it.id, start: Math.max(0, +v) }, "Move"));
    bind("dur", () => r3(it.dur), (v) => E.apply({ op: "trim_item", id: it.id, edge: "end", t: it.start + Math.max(0.05, +v) }, "Length"));
    let h = row("Start", num("start", 0.01, 0, null, "s")) + row("Length", num("dur", 0.01, 0.05, null, "s"));
    if (E.kind(it) === "video" || E.kind(it) === "audio") {
      bind("in", () => r3(it.in || 0), (v) => upd(it.id, { in: Math.max(0, Math.min((+it.srcDur || 1e9) - 0.05, +v)) }, "Source in"));
      h += E.isHold(it) ? row("Frame at", num("in", 0.01, 0, null, "s"), "The moment of the source file this freeze frame shows")
        : row("From source", num("in", 0.01, 0, null, "s"), "Where in the source file this item starts");
    }
    if (E.kind(it) !== "audio" && E.kind(it) !== "region") {
      bind("fadeIn", () => r3(it.fadeIn || 0), (v) => upd(it.id, { fadeIn: Math.max(0, +v) }, "Fade in"));
      bind("fadeOut", () => r3(it.fadeOut || 0), (v) => upd(it.id, { fadeOut: Math.max(0, +v) }, "Fade out"));
      h += row("Fade in / out", `${num("fadeIn", 0.05, 0, null)}${num("fadeOut", 0.05, 0, null, "s")}`, "Picture fades (drag the dots on the timeline item too)");
    }
    return h;
  }
  function visualPanel(it) {
    const k = E.kind(it), V = E.variant;
    // a library clip reads as "Game" over "Replay · 18 Dec · 01:01" (the file name is in the tooltip)
    let title, sub = "", full = "";
    const stem = it.clip ? String(it.clip).replace(/\.[^.]+$/, "") : "";
    if (k === "video" && it.clip && SC && (!it.name || it.name === stem)) { const l = clipLines({ name: it.clip }); title = l.title; sub = [l.kind, l.meta].filter(Boolean).join(" · "); full = it.clip; }
    else {
      title = k === "video" ? (it.name || E.fileName(it.src)) : k === "image" ? E.fileName(it.src) : k === "shape" ? SHAPE_LABEL[(it.shape || {}).kind || "rect"] || "Shape"
        : k === "region" ? ((it.region || {}).mode === "pixelate" ? "Pixelate" : "Blur") + " region" : "Text";
      full = it.src || "";
    }
    const kindName = k === "video" ? (E.isHold(it) ? "Freeze" : "Clip") : k === "image" ? "Photo" : k === "shape" ? "Shape" : k === "region" ? "Region" : "Text";
    let h = `<div class="ed-insp-h"${full ? ` title="${esc(full)}"` : ""}><span class="ed-kind ${k}">${kindName}</span><span class="ed-insp-t"><span>${esc(title || "")}</span>${sub ? `<span class="ed-insp-sub">${esc(sub)}</span>` : ""}</span></div>`;
    if (V === "phone") h += `<div class="ed-note">Editing the <b>phone version</b>. Position and crop changes here only affect the 9:16 export.</div>`;
    if (k === "text") h += textSection(it) + lowerThirdSection(it) + counterSection(it);
    if (k === "shape") h += shapeSection(it);
    if (k === "region") h += regionSection(it);
    h += sec("time", "Timing", timingRows(it));
    if (k === "video" && !E.isHold(it)) h += speedSection(it);
    h += layoutSection(it);
    if (hasPicture(it)) h += cropSection(it);
    if (k !== "region") h += animSection(it);
    if (hasPicture(it)) h += colorSection(it) + cameraSection(it);
    h += kfSection(it);
    if (k !== "region") h += transSection(it);
    if (k === "video" && !E.isHold(it)) h += audioSection(it);
    if (k === "video") h += sec("captions", "Captions", capGenHtml(true) + `<div class="ed-hint">Makes captions from this clip's sound, timed word by word.</div>`, false);
    if (E.hasPhone() || k === "video") h += phoneSection(it);
    h += `<div class="ed-btnrow ed-btnrow-even"><button class="gal-btn" data-act="split" title="Split at the playhead (S)">Split</button><button class="gal-btn" data-act="dup" title="Ctrl+D">Duplicate</button><button class="gal-btn" data-act="del" title="Delete">Delete</button></div>`;
    return h;
  }
  function textSection(it) {
    const t = () => it.text || {};
    const tset = (patch, label, merge) => upd(it.id, { text: patch }, label, merge);
    bind("text.value", () => t().value || "", (v, live) => tset({ value: v }, "Edit text", live ? mk(it.id, "tv") : ""));
    bind("text.font", () => t().font || "Segoe UI", (v) => tset({ font: v }, "Font"));
    bind("text.size", () => +t().size || 0.075, (v, live) => tset({ size: +v }, "Text size", mk(it.id, "ts")));
    bind("text.bold", () => !!t().bold, (v) => tset({ bold: v }, "Bold"));
    bind("text.italic", () => !!t().italic, (v) => tset({ italic: v }, "Italic"));
    bind("text.color", () => t().color || "#ffffff", (v) => tset({ color: v }, "Text colour", mk(it.id, "tc")));
    bind("text.align", () => t().align || "center", (v) => tset({ align: v }, "Align"));
    bind("text.valign", () => t().valign || "middle", (v) => tset({ valign: v }, "Align"));
    bind("text.ol", () => !!(t().outline || {}).on, (v) => tset({ outline: { on: v } }, "Outline"));
    bind("text.olc", () => (t().outline || {}).color || "#000000", (v) => tset({ outline: { color: v } }, "Outline colour", mk(it.id, "toc")));
    bind("text.olw", () => +(t().outline || {}).width || 0.1, (v) => tset({ outline: { width: +v } }, "Outline width", mk(it.id, "tow")));
    bind("text.sh", () => !!(t().shadow || {}).on, (v) => tset({ shadow: { on: v } }, "Shadow"));
    bind("text.bg", () => !!(t().bg || {}).on, (v) => tset({ bg: { on: v } }, "Text background"));
    bind("text.bgc", () => (t().bg || {}).color || "#000000", (v) => tset({ bg: { color: v } }, "Background colour", mk(it.id, "tbc")));
    bind("text.bgo", () => (t().bg || {}).opacity == null ? 0.55 : +(t().bg || {}).opacity, (v) => tset({ bg: { opacity: +v } }, "Background opacity", mk(it.id, "tbo")));
    const tx = t();
    return sec("text", "Text", `<textarea class="ed-ta" data-b="text.value" rows="3" spellcheck="true" placeholder="Type your text"></textarea>`
      + row("Font", select("text.font", FONTS.map(f => [f, f])))
      + row("Size", range("text.size", 0.02, 0.3, 0.005), "Relative to the canvas, so it stays readable in the phone version")
      + row("Style", `<span class="ed-chips">${chip("text.bold", "<b>B</b>", "Bold")}${chip("text.italic", "<i>I</i>", "Italic")}</span>`)
      + row("Colour", color("text.color"))
      + row("Align", segb("text.align", [["left", "Left"], ["center", "Centre"], ["right", "Right"]]))
      + row("Vertical", segb("text.valign", [["top", "Top"], ["middle", "Middle"], ["bottom", "Bottom"]]))
      + row("Outline", `<span class="ed-inline-ctl">${toggle("text.ol", "Outline")}${(tx.outline || {}).on ? color("text.olc") + range("text.olw", 0.02, 0.3, 0.01) : ""}</span>`)
      + row("Shadow", toggle("text.sh", "Shadow"))
      + row("Background", `<span class="ed-inline-ctl">${toggle("text.bg", "Background")}${(tx.bg || {}).on ? color("text.bgc") + range("text.bgo", 0, 1, 0.05) : ""}</span>`));
  }
  function speedSection(it) {
    bind("speed", () => String(it.speed == null ? 1 : it.speed), (v) => setSpeed(it, +v));
    bind("speedr", () => it.speed == null ? 1 : it.speed, (v, live) => setSpeed(it, +v, live));
    bind("interp", () => it.interp || "none", (v) => upd(it.id, { interp: v }, "Slow-motion smoothing"));
    const ramp = it.ramp || [];
    const rampRows = ramp.map((p, i) => {
      bind("ramp." + i + ".t", () => r3(p.t), (v) => setRamp(it, i, { t: Math.max(0, Math.min(it.dur, +v)) }));
      bind("ramp." + i + ".v", () => p.v, (v) => setRamp(it, i, { v: Math.max(0.1, Math.min(4, +v)) }));
      bind("ramp." + i + ".e", () => p.ease || "linear", (v) => setRamp(it, i, { ease: v }));
      return `<div class="ed-ramp-row">${num("ramp." + i + ".t", 0.05, 0, null, "s")}${num("ramp." + i + ".v", 0.05, 0.1, 4, "×")}${select("ramp." + i + ".e", EASES)}<button class="ed-mini" data-ramp-del="${i}" title="Remove this point">✕</button></div>`;
    }).join("");
    return sec("speed", "Speed", row("Speed", select("speed", [["0.25", "0.25× slow-mo"], ["0.5", "0.5× slow-mo"], ["0.75", "0.75×"], ["1", "1× normal"], ["1.5", "1.5×"], ["2", "2× fast"], ["4", "4× fast"]]), "Changes the clip's length")
      + row("", range("speedr", 0.1, 4, 0.05))
      + row("Smoothing", segb("interp", [["none", "Off", "Repeat frames (sharp)"], ["blend", "Blend", "Blend neighbouring frames"], ["mci", "Motion", "Make in-between frames from motion (slowest export)"]]), "How slow motion fills the frames in between")
      + `<div class="ed-sub">Speed ramp${ramp.length ? "" : " <span class='ed-hint-inline'>(speed changes over time)</span>"}</div>`
      + (ramp.length ? `<div class="ed-ramp-h"><span>At</span><span>Speed</span><span>Curve</span></div>` + rampRows : "")
      + `<div class="ed-btnrow"><button class="ed-mini" data-act="ramp-add" title="Add a ramp point at the playhead">+ Point at playhead</button><button class="ed-mini" data-act="ramp-slowmid" title="Normal → slow-mo in the middle → normal">Slow-mo moment</button>${ramp.length ? `<button class="ed-mini" data-act="ramp-clear">Clear ramp</button>` : ""}</div>`, !!(it.ramp && it.ramp.length) || (it.speed && it.speed !== 1));
  }
  function setSpeed(it, v, live) {
    v = Math.max(0.1, Math.min(4, v || 1));
    // keep the same source part: length scales with 1/speed (bounded by the source)
    const used = E.srcOffset(it, it.dur);
    let dur = used / v; if (+it.srcDur > 0) dur = Math.min(dur, (it.srcDur - (it.in || 0)) / v);
    return E.apply({ op: "update_item", id: it.id, set: { speed: v, dur: Math.max(0.05, Math.round(dur * 1e4) / 1e4), ramp: null } }, "Speed " + v + "×", live ? mk(it.id, "spd") : "");
  }
  function setRamp(it, i, patch) {
    const ramp = (it.ramp || []).map(p => Object.assign({}, p));
    Object.assign(ramp[i], patch); ramp.sort((a, b) => a.t - b.t);
    return upd(it.id, { ramp }, "Speed ramp");
  }
  function layoutSection(it) {
    const V = E.variant, g = E.geom(it, Math.max(0, pv.now() - it.start), V);
    const boxOf = () => E.geom(it, Math.max(0, Math.min(it.dur, pv.now() - it.start)), V).box;
    const setBox = (patch) => { const b = Object.assign({}, boxOf(), patch); return commitGeom(it, "box", { x: r4(b.x), y: r4(b.y), w: r4(Math.max(0.01, b.w)), h: r4(Math.max(0.01, b.h)) }, Math.max(0, Math.min(it.dur, pv.now() - it.start))); };
    for (const k of ["x", "y", "w", "h"]) bind("box." + k, () => Math.round(boxOf()[k] * 1000) / 10, (v) => setBox({ [k]: +v / 100 }));
    bind("fit", () => (V !== "main" && it.variants && it.variants[V] && it.variants[V].fit) || it.fit || "contain", (v) => V === "main" ? upd(it.id, { fit: v }, "Fit") : upd(it.id, { variants: { [V]: { fit: v } } }, "Fit"));
    bind("opacity", () => E.kfAt(it, "opacity", Math.max(0, pv.now() - it.start), it.opacity == null ? 1 : +it.opacity), (v, live) => {
      const lt = Math.max(0, Math.min(it.dur, pv.now() - it.start));
      if (it.kf && it.kf.opacity && it.kf.opacity.length) return E.apply({ op: "set_keyframe", id: it.id, prop: "opacity", t: lt, value: +v, ease: ui.kfEase }, "Opacity keyframe", mk(it.id, "opk" + lt));
      return upd(it.id, { opacity: +v }, "Opacity", mk(it.id, "op"));
    });
    return sec("layout", "Position", `<div class="ed-lay-grid">${LAYOUTS.map(([k, l]) => `<button class="ed-lay" data-layout="${k}" title="${l}">${layIcon(k)}</button>`).join("")}</div>`
      + (hasPicture(it) ? row("Fit", segb("fit", [["contain", "Fit", "Show the whole picture"], ["cover", "Fill", "Fill the box, cut the edges"], ["fill", "Stretch", "Stretch to the box"]])) : "")
      + row("X / Y", `${num("box.x", 0.5, -100, 200)}${num("box.y", 0.5, -100, 200, "%")}`)
      + row("W / H", `${num("box.w", 0.5, 1, 300)}${num("box.h", 0.5, 1, 300, "%")}`)
      + (E.kind(it) !== "region" ? row("Opacity", range("opacity", 0, 1, 0.01)) : "")
      + (g.auto ? `<div class="ed-hint">Phone: this full-frame clip is cropped to 9:16 automatically. Drag it in the preview to pan.</div>` : `<div class="ed-hint">Drag in the preview to move; handles resize (Shift keeps the shape, Alt turns snapping off).</div>`));
  }
  function layIcon(k) {
    const r = { full: [0, 0, 24, 14], center: [5, 3, 14, 8], left: [0, 0, 12, 14], right: [12, 0, 12, 14], top: [0, 0, 24, 7], bottom: [0, 7, 24, 7], "pip-tl": [1, 1, 8, 5], "pip-tr": [15, 1, 8, 5], "pip-bl": [1, 8, 8, 5], "pip-br": [15, 8, 8, 5], side: [0, 0, 12, 14, 12, 0, 12, 14], stack: [0, 0, 24, 7, 0, 7, 24, 7], grid: [0, 0, 12, 7, 12, 0, 12, 7, 0, 7, 12, 7, 12, 7, 12, 7] }[k] || [0, 0, 24, 14];
    let rects = ""; for (let i = 0; i < r.length; i += 4) rects += `<rect x="${r[i] + 0.5}" y="${r[i + 1] + 0.5}" width="${r[i + 2] - 1}" height="${r[i + 3] - 1}" rx="1" fill="currentColor" opacity=".75"/>`;
    return `<svg viewBox="0 0 24 14" width="30" height="18"><rect x=".5" y=".5" width="23" height="13" rx="1.5" fill="none" stroke="currentColor" opacity=".45"/>${rects}</svg>`;
  }
  function cropSection(it) {
    const V = E.variant;
    const cropOf = () => E.geom(it, Math.max(0, Math.min(it.dur, pv.now() - it.start)), V).crop;
    for (const k of ["x", "y", "w", "h"]) bind("crop." + k, () => Math.round(cropOf()[k] * 1000) / 10, (v) => { const c = Object.assign({}, cropOf(), { [k]: Math.max(0, Math.min(1, +v / 100)) }); c.w = Math.min(c.w, 1 - c.x); c.h = Math.min(c.h, 1 - c.y); return commitGeom(it, "crop", { x: r4(c.x), y: r4(c.y), w: r4(c.w), h: r4(c.h) }, Math.max(0, pv.now() - it.start)); });
    bind("cropAspect", () => ui.cropAspect, (v) => { ui.cropAspect = v; if (v !== "free") applyCropAspect(it, v); });
    return sec("crop", "Crop", (hasPicture(it) ? `<div class="ed-btnrow ed-btnrow-even"><button class="gal-btn" data-act="crop-dlg" title="Crop in a big frame: shapes, pixel sizes, remove black bars">Crop and resize…</button></div>` : "")
      + `<div class="ed-btnrow"><button class="gal-btn${ui.crop ? " primary" : ""}" data-act="crop">${ui.crop ? "Done cropping" : "Crop in the preview"}</button><button class="gal-btn" data-act="crop-reset">Reset</button></div>`
      + row("Shape", select("cropAspect", [["free", "Free"], ["canvas", "Same as canvas"], ["16:9", "16:9"], ["21:9", "21:9"], ["9:16", "9:16"], ["1:1", "1:1"], ["4:3", "4:3"]]), "Keeps the crop window to this shape")
      + row("X / Y", `${num("crop.x", 0.5, 0, 100)}${num("crop.y", 0.5, 0, 100, "%")}`)
      + row("W / H", `${num("crop.w", 0.5, 1, 100)}${num("crop.h", 0.5, 1, 100, "%")}`), ui.crop || !E.isFull(it.crop));
  }
  function applyCropAspect(it, a) {
    const sw = +it.srcW || 16, sh = +it.srcH || 9;
    let want; if (a === "canvas") { const c = E.canvasSize(); want = c.w / c.h; } else { const [x, y] = a.split(":").map(Number); want = x / y; }
    const cur = E.geom(it, Math.max(0, pv.now() - it.start), E.variant).crop;
    const cx = cur.x + cur.w / 2, cy = cur.y + cur.h / 2;
    let w = cur.w, h = w * (sw / sh) / want;
    if (h > 1) { h = 1; w = h * want / (sw / sh); }
    const c = { x: Math.max(0, Math.min(1 - w, cx - w / 2)), y: Math.max(0, Math.min(1 - h, cy - h / 2)), w, h };
    commitGeom(it, "crop", { x: r4(c.x), y: r4(c.y), w: r4(c.w), h: r4(c.h) }, Math.max(0, pv.now() - it.start));
  }
  function kfSection(it) {
    bind("kfEase", () => ui.kfEase, (v) => { ui.kfEase = v; saveUi(); });
    const lt = Math.max(0, Math.min(it.dur, pv.now() - it.start));
    const list = [];
    for (const p of ["box", "crop", "opacity"]) for (const k of ((it.kf || {})[p] || [])) list.push({ p, k });
    list.sort((a, b) => a.k.t - b.k.t);
    const name = { box: "Position", crop: "Zoom / pan", opacity: "Opacity" };
    const pic = hasPicture(it), reg = E.kind(it) === "region";
    return sec("kf", pic ? "Keyframes (zoom / pan)" : "Keyframes", `<div class="ed-hint">${pic ? "Keyframes animate position, crop (zoom / pan) and opacity. With keyframes on, moving or cropping in the preview sets a keyframe at the playhead." : reg ? "Keyframes move the region over time (to follow something on screen). Moving it in the preview sets a keyframe at the playhead." : "Keyframes animate position and opacity. Moving it in the preview sets a keyframe at the playhead."}</div>`
      + `<div class="ed-btnrow"><button class="ed-mini" data-kf-add="box" title="Keyframe the position here (Shift+K)">◆ Position</button>${pic ? `<button class="ed-mini" data-kf-add="crop" title="Keyframe the crop here (zoom / pan)">◆ Zoom / pan</button>` : ""}${reg ? "" : `<button class="ed-mini" data-kf-add="opacity" title="Keyframe the opacity here">◆ Opacity</button>`}</div>`
      + (pic ? `<div class="ed-btnrow"><button class="ed-mini" data-act="zoom-in" title="Slow zoom in over the whole item">Ken Burns zoom in</button><button class="ed-mini" data-act="zoom-punch" title="Quick punch-in at the playhead">Punch in here</button></div>` : "")
      + row("Curve", select("kfEase", EASES), "The curve of the next keyframe you set")
      + (list.length ? `<div class="ed-list">` + list.map(({ p, k }) => `<div class="ed-li${Math.abs(k.t - lt) < 0.02 ? " on" : ""}"><span class="ed-kf-dot ${p}">◆</span><span class="ed-li-t">${E.fmt(it.start + k.t, true)}</span><span class="ed-li-n">${name[p]} · ${esc((EASES.find(e => e[0] === k.ease) || ["", "Linear"])[1])}</span><button class="ed-mini" data-kf-go="${k.t}">Go</button><button class="ed-mini" data-kf-del="${p}|${k.t}">✕</button></div>`).join("") + `</div>` : ""), !!it.kf);
  }
  function transSection(it) {
    bind("trans.type", () => (it.trans && it.trans.type) || "none", (v) => E.apply({ op: "set_transition", id: it.id, type: v, dur: (it.trans && it.trans.dur) || 0.5 }, v === "none" ? "Remove transition" : "Transition"));
    bind("trans.dur", () => (it.trans && it.trans.dur) || 0.5, (v) => it.trans && E.apply({ op: "set_transition", id: it.id, type: it.trans.type, dur: +v }, "Transition length"));
    return sec("transition", "Transition in", row("Type", select("trans.type", [["none", "None (cut)"]].concat(TRANSITIONS.map(t => [t, TRANS_LABEL[t]]))), "Blends in from the item before it on the same track")
      + (it.trans ? row("Length", num("trans.dur", 0.05, 0.05, 10, "s")) : "")
      + `<div class="ed-hint">Pick a type to overlap this item with the one before it. Right-click an item for a quick cross fade.</div>`, !!it.trans);
  }
  // ── effects pack sections ──
  function animSection(it) {
    const an = () => it.anim || {};
    const types = Object.keys(ANIM_LABEL).filter(t => t !== "typewriter" || E.kind(it) === "text");
    let h = "";
    for (const side of ["in", "out"]) {
      const cur = () => an()[side] || null;
      bind("anim." + side + ".type", () => (cur() && cur().type) || "none", (v) => {
        if (v === "none") return cur() ? upd(it.id, { anim: { [side]: null } }, "Animation off") : null;
        const o = cur() || {};
        return upd(it.id, { anim: { [side]: { type: v, dur: o.dur || 0.5, ease: o.ease || "out" } } }, (side === "in" ? "In" : "Out") + " animation");
      });
      bind("anim." + side + ".dur", () => r3((cur() || {}).dur || 0.5), (v) => cur() && upd(it.id, { anim: { [side]: { dur: Math.max(0.05, Math.min(10, +v || 0.5)) } } }, "Animation length"));
      bind("anim." + side + ".ease", () => (cur() || {}).ease || "out", (v) => cur() && upd(it.id, { anim: { [side]: { ease: v } } }, "Animation curve"));
      h += row(side === "in" ? "In" : "Out", select("anim." + side + ".type", [["none", "None"]].concat(types.map(t => [t, ANIM_LABEL[t]]))), side === "in" ? "How it comes in" : "How it goes out (the in animation played backwards)");
      if (an()[side]) h += row("", `${num("anim." + side + ".dur", 0.05, 0.05, 10, "s")}${select("anim." + side + ".ease", ANIM_EASES)}`, "Length and curve");
    }
    return sec("anim", "Animation", h + `<div class="ed-hint">Plays at the start and end of the item, on top of its fades and keyframes.</div>`, !!(it.anim && (it.anim.in || it.anim.out)));
  }
  function colorSection(it) {
    const c = () => it.color || {};
    bind("col.look", () => it.color ? (c().look || "custom") : "none", (v) => v === "custom" ? null : E.apply({ op: "set_look", id: it.id, look: v }, v === "none" ? "Remove look" : "Look: " + (LOOK_LABEL[v] || v)));
    const sl = [["brightness", "Brightness", -1, 1, 0], ["contrast", "Contrast", 0, 2, 1], ["saturation", "Saturation", 0, 2, 1], ["warmth", "Warmth", -1, 1, 0], ["vignette", "Vignette", 0, 1, 0]];
    for (const [k, , , , def] of sl) bind("col." + k, () => c()[k] == null ? def : +c()[k], (v) => upd(it.id, { color: { [k]: Math.round(+v * 1000) / 1000, look: "custom" } }, "Colour", mk(it.id, "col" + k)));
    return sec("color", "Colour", row("Look", select("col.look", [["none", "None"]].concat(Object.keys(LOOK_LABEL).map(k => [k, LOOK_LABEL[k]]), [["custom", "Custom"]])), "A ready-made colour look; the sliders fine-tune it")
      + sl.map(([k, label, lo, hi]) => row(label, range("col." + k, lo, hi, 0.01))).join("")
      + `<div class="ed-btnrow"><button class="ed-mini" data-act="col-reset"${it.color ? "" : " disabled"}>Reset colour</button></div>`, !!it.color);
  }
  const FX_DEF = { shake: { dur: 1, amount: 0.5, speed: 8 }, punch: { dur: 0.6, amount: 0.15 }, flash: { dur: 0.35, amount: 1, color: "#ffffff" } };
  function setFx(it, i, patch, label, merge) {
    const fx = (it.fx || []).map(f => Object.assign({}, f));
    if (patch == null) fx.splice(i, 1); else Object.assign(fx[i], patch);
    return upd(it.id, { fx: fx.length ? fx : null }, label || "Camera effect", merge);
  }
  function cameraSection(it) {
    const fx = it.fx || [];
    bind("freezeHold", () => String(ui.freezeHold || 2), (v) => { ui.freezeHold = +v; });
    const rows = fx.map((f, i) => {
      const ty = String(f.type || "shake");
      bind("fx." + i + ".t", () => r3(f.t || 0), (v) => setFx(it, i, { t: Math.max(0, Math.min(it.dur, +v || 0)) }, "Move effect"));
      bind("fx." + i + ".dur", () => r3(f.dur || FX_DEF[ty].dur), (v) => setFx(it, i, { dur: Math.max(0.05, Math.min(10, +v || FX_DEF[ty].dur)) }, "Effect length"));
      bind("fx." + i + ".amount", () => f.amount == null ? FX_DEF[ty].amount : +f.amount, (v) => setFx(it, i, { amount: +v }, "Effect strength", mk(it.id, "fxa" + i)));
      return `<div class="ed-fx-item"><div class="ed-fx-h"><span class="ed-fx-n">${esc(FX_LABEL[ty] || ty)}</span><button class="ed-mini" data-fx-go="${i}" title="Go to this effect">Go</button><button class="ed-mini" data-fx-del="${i}" title="Remove this effect" aria-label="Remove this effect">✕</button></div>`
        + row("At / length", `${num("fx." + i + ".t", 0.05, 0, null)}${num("fx." + i + ".dur", 0.05, 0.05, 10, "s")}`, "Start (from the item start) and length")
        + row("Strength", range("fx." + i + ".amount", 0, 1, 0.01)) + `</div>`;
    }).join("");
    const holdOpts = [["1", "1 s"], ["2", "2 s"], ["3", "3 s"], ["5", "5 s"]];
    return sec("camera", "Camera effects", (rows ? `<div class="ed-fx-list">${rows}</div>` : `<div class="ed-hint">Shake, zoom punch and flash at moments of the clip.</div>`)
      + `<div class="ed-btnrow"><button class="ed-mini" data-fx-add="shake" title="Camera shake at the playhead">+ Shake</button><button class="ed-mini" data-fx-add="punch" title="A quick zoom in and back out at the playhead">+ Zoom punch</button><button class="ed-mini" data-fx-add="flash" title="A white flash at the playhead">+ Flash</button></div>`
      + (E.kind(it) === "video" && !E.isHold(it) ? row("Freeze frame", `<span class="ed-inline-ctl">${select("freezeHold", holdOpts)}<button class="ed-mini" data-act="freeze" title="Stop on the frame at the playhead, then play on (the rest of the track moves later)">Freeze here</button></span>`, "Holds the frame at the playhead") : ""), fx.length > 0);
  }
  const LINE_DIRS = { lr: [0.05, 0.5, 0.95, 0.5], rl: [0.95, 0.5, 0.05, 0.5], tb: [0.5, 0.05, 0.5, 0.95], bt: [0.5, 0.95, 0.5, 0.05], d1: [0.05, 0.05, 0.95, 0.95], d2: [0.05, 0.95, 0.95, 0.05] };
  function lineDir(ln) {
    ln = ln || {};
    const v = [ln.x1 == null ? 0.05 : +ln.x1, ln.y1 == null ? 0.5 : +ln.y1, ln.x2 == null ? 0.95 : +ln.x2, ln.y2 == null ? 0.5 : +ln.y2];
    for (const k in LINE_DIRS) if (LINE_DIRS[k].every((x, i) => Math.abs(x - v[i]) < 1e-3)) return k;
    return "";
  }
  function shapeSection(it) {
    const s = () => it.shape || {}, sset = (patch, label, merge) => upd(it.id, { shape: patch }, label, merge);
    const kind = s().kind || "rect", closed = kind === "rect" || kind === "ellipse";
    bind("sh.kind", () => kind, (v) => sset(v === "line" || v === "arrow" ? { kind: v, line: (s().line || { x1: 0.05, y1: 0.5, x2: 0.95, y2: 0.5 }) } : { kind: v }, "Shape: " + SHAPE_LABEL[v]));
    bind("sh.st", () => (s().stroke || {}).on !== false, (v) => sset({ stroke: { on: v } }, v ? "Outline on" : "Outline off"));
    bind("sh.stc", () => (s().stroke || {}).color || "#ff3b30", (v) => sset({ stroke: { color: v } }, "Outline colour", mk(it.id, "shc")));
    bind("sh.stw", () => +(s().stroke || {}).width || 0.008, (v) => sset({ stroke: { width: +v } }, "Outline width", mk(it.id, "shw")));
    bind("sh.fi", () => !!(s().fill || {}).on, (v) => sset({ fill: { on: v } }, v ? "Fill on" : "Fill off"));
    bind("sh.fic", () => (s().fill || {}).color || "#ff3b30", (v) => sset({ fill: { color: v } }, "Fill colour", mk(it.id, "sfc")));
    bind("sh.fio", () => (s().fill || {}).opacity == null ? 0.35 : +(s().fill || {}).opacity, (v) => sset({ fill: { opacity: +v } }, "Fill opacity", mk(it.id, "sfo")));
    bind("sh.rad", () => +s().radius || 0, (v) => sset({ radius: +v }, "Corner radius", mk(it.id, "srd")));
    bind("sh.dir", () => lineDir(s().line), (v) => { const d = LINE_DIRS[v]; if (d) sset({ line: { x1: d[0], y1: d[1], x2: d[2], y2: d[3] } }, "Direction"); });
    bind("sh.head", () => s().head == null ? 0.035 : +s().head, (v) => sset({ head: +v }, "Arrow head", mk(it.id, "shh")));
    bind("sh.dr", () => !!(s().draw || {}).on, (v) => sset({ draw: { on: v, dur: (s().draw || {}).dur || 0.6 } }, v ? "Draw on" : "Draw on off"));
    bind("sh.drd", () => r3((s().draw || {}).dur || 0.6), (v) => sset({ draw: { dur: Math.max(0.05, Math.min(10, +v || 0.6)) } }, "Draw on length"));
    const st = s().stroke || {}, fi = s().fill || {};
    return sec("shape", "Shape", row("Shape", segb("sh.kind", Object.keys(SHAPE_LABEL).map(k => [k, SHAPE_LABEL[k]])))
      + row("Outline", `<span class="ed-inline-ctl">${toggle("sh.st", "Outline")}${st.on !== false ? color("sh.stc") + range("sh.stw", 0.002, 0.04, 0.001) : ""}</span>`, "Line colour and width")
      + (closed ? row("Fill", `<span class="ed-inline-ctl">${toggle("sh.fi", "Fill")}${fi.on ? color("sh.fic") + range("sh.fio", 0, 1, 0.05) : ""}</span>`, "Fill colour and opacity") : "")
      + (kind === "rect" ? row("Corners", range("sh.rad", 0, 0.5, 0.01), "Round the corners") : "")
      + (kind === "line" || kind === "arrow" ? row("Direction", select("sh.dir", [["", "Custom"], ["lr", "Left to right"], ["rl", "Right to left"], ["tb", "Top to bottom"], ["bt", "Bottom to top"], ["d1", "Down right"], ["d2", "Up right"]]), "Which way it points inside its box") : "")
      + (kind === "arrow" ? row("Head", range("sh.head", 0.01, 0.1, 0.002), "Size of the arrow head") : "")
      + row("Draw on", `<span class="ed-inline-ctl">${toggle("sh.dr", "Draw on")}${(s().draw || {}).on ? num("sh.drd", 0.05, 0.05, 10, "s") : ""}</span>`, "Draws the line in at the start of the item"));
  }
  function regionSection(it) {
    const r = () => it.region || {};
    bind("rg.mode", () => r().mode === "pixelate" ? "pixelate" : "blur", (v) => upd(it.id, { region: { mode: v, amount: v === "pixelate" ? 24 : 18 } }, v === "pixelate" ? "Pixelate" : "Blur"));
    bind("rg.amount", () => r().amount == null ? (r().mode === "pixelate" ? 24 : 18) : +r().amount, (v) => upd(it.id, { region: { amount: +v } }, "Region strength", mk(it.id, "rga")));
    return sec("region", "Region", row("Effect", segb("rg.mode", [["blur", "Blur", "Blur what is under the box"], ["pixelate", "Pixelate", "Big square pixels over what is under the box"]]))
      + row(r().mode === "pixelate" ? "Block size" : "Strength", range("rg.amount", 2, 120, 1), "In pixels of a 1080p picture")
      + `<div class="ed-hint">Hides a name, a chat or a number. It changes everything below it (lower tracks and earlier items). Set position keyframes to follow something that moves.</div>`);
  }
  function lowerThirdSection(it) {
    const t = () => it.text || {}, tset = (patch, label, merge) => upd(it.id, { text: patch }, label, merge);
    bind("lt.sub", () => t().sub || "", (v, live) => tset({ sub: v ? v : null }, "Second line", live ? mk(it.id, "lts") : ""));
    bind("lt.subc", () => t().subColor || "#d9d9de", (v) => tset({ subColor: v }, "Second line colour", mk(it.id, "ltc")));
    bind("lt.subs", () => t().subSize == null ? (+t().size || 0.075) * 0.55 : +t().subSize, (v) => tset({ subSize: +v }, "Second line size", mk(it.id, "ltz")));
    bind("lt.acc", () => !!t().accent, (v) => tset({ accent: v ? "#ff3b30" : null }, v ? "Accent bar on" : "Accent bar off"));
    bind("lt.accc", () => t().accent || "#ff3b30", (v) => tset({ accent: v }, "Accent colour", mk(it.id, "lta")));
    return sec("lower", "Lower third", `<textarea class="ed-ta" data-b="lt.sub" rows="2" spellcheck="true" placeholder="Second line (smaller), e.g. a title"></textarea>`
      + (t().sub ? row("Second line", `<span class="ed-inline-ctl">${color("lt.subc")}${range("lt.subs", 0.015, 0.15, 0.002)}</span>`, "Colour and size of the second line") : "")
      + row("Accent bar", `<span class="ed-inline-ctl">${toggle("lt.acc", "Accent bar")}${t().accent ? color("lt.accc") : ""}</span>`, "A coloured bar on the left of the text")
      + `<div class="ed-btnrow"><button class="ed-mini" data-act="lt-style" title="Bottom left, dark box, accent bar, slides in">Lower third style</button></div>`, !!(t().sub || t().accent));
  }
  function counterSection(it) {
    const cn = () => (it.text || {}).counter || null, tset = (patch, label, merge) => upd(it.id, { text: patch }, label, merge);
    const on = !!(cn() && cn().on !== false), mode = on && cn().mode === "keys" ? "keys" : "markers";
    bind("cn.on", () => on, (v) => tset({ counter: v ? { on: true, mode: "markers", from: 0, step: 1, decimals: 0 } : null }, v ? "Counter on" : "Counter off"));
    bind("cn.mode", () => mode, (v) => tset({ counter: v === "keys" ? { mode: "keys", keys: (cn() && cn().keys) || [{ t: 0, v: 0, ease: "linear" }, { t: r3(Math.max(0.1, it.dur - 0.5)), v: 100, ease: "linear" }] } : { mode: "markers" } }, "Counter mode"));
    bind("cn.from", () => (cn() || {}).from == null ? 0 : +cn().from, (v) => tset({ counter: { from: +v || 0 } }, "Counter start"));
    bind("cn.step", () => (cn() || {}).step == null ? 1 : +cn().step, (v) => tset({ counter: { step: +v || 0 } }, "Counter step"));
    bind("cn.dec", () => String((cn() || {}).decimals || 0), (v) => tset({ counter: { decimals: +v } }, "Counter decimals"));
    const keys = on && mode === "keys" ? (cn().keys || []) : [];
    const setKeys = (ks, label) => tset({ counter: { keys: ks.slice().sort((a, b) => a.t - b.t) } }, label || "Counter keys");
    const keyRows = keys.map((k, i) => {
      bind("cn.k." + i + ".t", () => r3(k.t), (v) => setKeys(keys.map((q, j) => j === i ? Object.assign({}, q, { t: Math.max(0, Math.min(it.dur, +v || 0)) }) : q)));
      bind("cn.k." + i + ".v", () => +k.v || 0, (v) => setKeys(keys.map((q, j) => j === i ? Object.assign({}, q, { v: +v || 0 }) : q)));
      bind("cn.k." + i + ".e", () => k.ease || "linear", (v) => setKeys(keys.map((q, j) => j === i ? Object.assign({}, q, { ease: v }) : q)));
      return `<div class="ed-ramp-row">${num("cn.k." + i + ".t", 0.05, 0, null, "s")}${num("cn.k." + i + ".v", 1, null, null)}${select("cn.k." + i + ".e", [["linear", "Count"], ["inout", "Soft"], ["hold", "Jump"]])}<button class="ed-mini" data-cnk-del="${i}" title="Remove this key" aria-label="Remove this key">✕</button></div>`;
    }).join("");
    return sec("counter", "Counter", row("Counter", toggle("cn.on", "Counter"), "A number in the text that counts up")
      + (on ? row("Counts", segb("cn.mode", [["markers", "At markers", "Goes up by the step at each marker"], ["keys", "Between keys", "Runs from value to value over time"]]))
        + (mode === "markers" ? row("Start / step", `${num("cn.from", 1, null, null)}${num("cn.step", 1, null, null)}`, "The first value and how much each marker adds")
          : `<div class="ed-ramp-h"><span>At</span><span>Value</span><span>Then</span></div>` + keyRows + `<div class="ed-btnrow"><button class="ed-mini" data-act="cnk-add">+ Key at playhead</button></div>`)
        + row("Decimals", select("cn.dec", [["0", "0"], ["1", "1"], ["2", "2"]]))
        + `<div class="ed-hint">Write <b>{n}</b> in the text where the number goes (else it is added at the end), e.g. "Kills: {n}".</div>` : ""), on);
  }

  function audioSection(it) {
    const au = it.audio || {};
    const rowFor = (k, label, tip) => {
      const s = au[k] || {}, has = k === "game" || !!s.path;
      bind("au." + k, () => k === "game" ? s.on !== false : !!s.on, (v) => upd(it.id, { audio: { [k]: { on: v } } }, label + (v ? " on" : " off")));
      bind("au." + k + ".v", () => s.vol == null ? 1 : +s.vol, (v) => upd(it.id, { audio: { [k]: { vol: +v } } }, label + " volume", mk(it.id, "au" + k)));
      return `<div class="ed-au${has ? "" : " off"}" title="${esc(has ? tip : "This clip has no " + label.toLowerCase() + " recording")}">${has ? toggle("au." + k, label) : `<button class="toggle" disabled aria-checked="false"></button>`}<span class="ed-au-l">${label}</span>${has ? range("au." + k + ".v", 0, 2, 0.01) : `<span class="ed-hint-inline">none</span>`}</div>`;
    };
    return sec("audio", "Sound", rowFor("game", "Game", "The clip's own sound") + rowFor("mic", "Mic", "Your microphone (recorded separately)") + rowFor("chat", "Chat", "Voice chat (Discord etc., recorded separately)")
      + `<div class="ed-hint">Volume up to 200%. Mute or solo whole tracks on the timeline's left.</div>`);
  }
  function phoneSection(it) {
    const pvn = it.variants && it.variants.phone, hidden = !!(pvn && pvn.hidden);
    bind("ph.hide", () => hidden, (v) => upd(it.id, { variants: { phone: { hidden: v } } }, v ? "Hide in phone version" : "Show in phone version"));
    return sec("phone", "Phone version", (E.hasPhone() ? row("Hide in phone", toggle("ph.hide", "Hide in the phone version"), "Leave this item out of the 9:16 version") : "")
      + `<div class="ed-btnrow">${E.kind(it) === "video" ? `<button class="ed-mini" data-act="phone-two" title="Top half = one crop, bottom half = another crop of this clip (e.g. game + facecam)">Phone layout from two crops</button>` : ""}`
      + `${E.variant === "main" ? `<button class="ed-mini" data-act="phone-edit">Edit in phone preview</button>` : ""}${pvn && (pvn.box || pvn.crop) ? `<button class="ed-mini" data-act="phone-reset">Reset phone layout</button>` : ""}</div>`
      + (it.phonePair ? `<div class="ed-hint">This is the bottom crop of a phone layout. It only shows in the phone version.</div>` : ""), E.variant === "phone" || !!pvn);
  }
  function musicPanel(it) {
    const d = it.duck || {};
    bind("vol", () => it.vol == null ? 1 : +it.vol, (v) => upd(it.id, { vol: +v }, "Music volume", mk(it.id, "vol")));
    bind("mfadeIn", () => r3(it.fadeIn || 0), (v) => upd(it.id, { fadeIn: Math.max(0, +v) }, "Fade in"));
    bind("mfadeOut", () => r3(it.fadeOut || 0), (v) => upd(it.id, { fadeOut: Math.max(0, +v) }, "Fade out"));
    bind("duck.on", () => !!d.on, (v) => upd(it.id, { duck: { on: v, by: d.by || ["mic", "chat"], db: d.db == null ? -12 : d.db, attack: d.attack || 80, release: d.release || 400 } }, v ? "Ducking on" : "Ducking off"));
    for (const k of ["mic", "chat", "game"]) bind("duck.by." + k, () => (d.by || ["mic", "chat"]).includes(k), (v) => { const by = new Set(d.by || ["mic", "chat"]); v ? by.add(k) : by.delete(k); upd(it.id, { duck: { by: [...by] } }, "Ducking"); });
    bind("duck.db", () => d.db == null ? -12 : +d.db, (v) => upd(it.id, { duck: { db: +v } }, "Ducking amount", mk(it.id, "ddb")));
    bind("duck.attack", () => d.attack || 80, (v) => upd(it.id, { duck: { attack: +v } }, "Ducking speed"));
    bind("duck.release", () => d.release || 400, (v) => upd(it.id, { duck: { release: +v } }, "Ducking speed"));
    return `<div class="ed-insp-h" title="${esc(it.src || "")}"><span class="ed-kind audio">Music</span><span class="ed-insp-t"><span>${esc(it.name || E.fileName(it.src))}</span></span></div>`
      + sec("m", "Music", row("Volume", range("vol", 0, 2, 0.01)) + timingRows(it) + row("Fade in / out", `${num("mfadeIn", 0.1, 0)}${num("mfadeOut", 0.1, 0, null, "s")}`))
      + sec("duck", "Ducking", row("Duck music", toggle("duck.on", "Lower the music under voices"), "Turns the music down while someone talks")
        + (d.on ? row("Listen to", `<span class="ed-chips">${chip("duck.by.mic", "Mic", "Duck under the mic")}${chip("duck.by.chat", "Chat", "Duck under voice chat")}${chip("duck.by.game", "Game", "Duck under the game sound")}</span>`)
          + row("Lower by", `${range("duck.db", -30, -3, 1)}<span class="ed-val" data-show="duck.db"></span>`)
          + row("Down / up", `${num("duck.attack", 10, 10, 2000)}${num("duck.release", 10, 50, 5000, "ms")}`, "How fast the music goes down and comes back (milliseconds)") : "")
        + `<div class="ed-hint">The preview plays the ducking too.</div>`)
      + `<div class="ed-btnrow"><button class="gal-btn" data-act="split">Split</button><button class="gal-btn" data-act="dup">Duplicate</button><button class="gal-btn" data-act="del">Delete</button></div>`;
  }
  function captionPanel(c) {
    const tr = E.track(c.__cap) || {}, st = tr.style || {};
    const cset = (set, label, merge) => E.apply({ op: "update_item", id: c.id, set }, label, merge);
    const sset = (patch, label, merge) => E.apply({ op: "update_track", id: tr.id, set: { style: patch } }, label, merge);
    bind("cap.text", () => c.text || "", (v, live) => cset({ text: v, words: null }, "Edit caption", live ? mk(c.id, "ct") : ""));
    bind("cap.start", () => r3(c.start), (v) => E.apply({ op: "move_item", id: c.id, start: Math.max(0, +v) }, "Move caption"));
    bind("cap.dur", () => r3(c.dur), (v) => cset({ dur: Math.max(0.05, +v) }, "Caption length"));
    bind("cs.font", () => st.font || "Segoe UI", (v) => sset({ font: v }, "Caption font"));
    bind("cs.size", () => +st.size || 0.055, (v) => sset({ size: +v }, "Caption size", mk(tr.id, "cs")));
    bind("cs.color", () => st.color || "#ffffff", (v) => sset({ color: v }, "Caption colour", mk(tr.id, "cc")));
    bind("cs.bold", () => st.bold !== false, (v) => sset({ bold: v }, "Caption bold"));
    bind("cs.ol", () => !!(st.outline || {}).on, (v) => sset({ outline: { on: v } }, "Caption outline"));
    bind("cs.olc", () => (st.outline || {}).color || "#000000", (v) => sset({ outline: { color: v } }, "Outline colour", mk(tr.id, "coc")));
    bind("cs.bg", () => !!(st.bg || {}).on, (v) => sset({ bg: { on: v } }, "Caption box"));
    bind("cs.bgo", () => (st.bg || {}).opacity == null ? 0.55 : +(st.bg || {}).opacity, (v) => sset({ bg: { opacity: +v } }, "Caption box", mk(tr.id, "cbo")));
    bind("cs.y", () => (st.pos || {}).y == null ? 0.86 : +(st.pos || {}).y, (v) => sset({ pos: { x: (st.pos || {}).x == null ? 0.5 : st.pos.x, y: +v } }, "Caption position", mk(tr.id, "cy")));
    bind("cs.align", () => st.align || "center", (v) => sset({ align: v }, "Caption align"));
    bind("cs.hl", () => !!st.highlight, (v) => sset({ highlight: v ? "#ffd23f" : "" }, "Word highlight"));
    bind("cs.hlc", () => st.highlight || "#ffd23f", (v) => sset({ highlight: v }, "Highlight colour", mk(tr.id, "chl")));
    return `<div class="ed-insp-h"><span class="ed-kind caption">Caption</span><span class="ed-insp-t"><span>${esc((c.text || "").length > 60 ? c.text.slice(0, 58) + "…" : (c.text || ""))}</span></span></div>`
      + sec("cap", "Caption", `<textarea class="ed-ta" data-b="cap.text" rows="3" placeholder="What is said"></textarea>`
        + row("Start", num("cap.start", 0.01, 0, null, "s")) + row("Length", num("cap.dur", 0.01, 0.05, null, "s"))
        + (c.words && c.words.length ? `<div class="ed-hint">${c.words.length} timed words (editing the text drops the word timing).</div>` : "")
        + `<div class="ed-btnrow"><button class="ed-mini" data-act="cap-add">+ Caption after</button><button class="ed-mini" data-act="split">Split at playhead</button><button class="ed-mini" data-act="del">Delete</button></div>`)
      + sec("cstyle", "Caption style (whole track)", row("Font", select("cs.font", FONTS.map(f => [f, f]))) + row("Size", range("cs.size", 0.03, 0.12, 0.002)) + row("Colour", color("cs.color")) + row("Bold", toggle("cs.bold", "Bold"))
        + row("Outline", `<span class="ed-inline-ctl">${toggle("cs.ol", "Outline")}${(st.outline || {}).on ? color("cs.olc") : ""}</span>`)
        + row("Box behind", `<span class="ed-inline-ctl">${toggle("cs.bg", "Box")}${(st.bg || {}).on ? range("cs.bgo", 0, 1, 0.05) : ""}</span>`)
        + row("Height", range("cs.y", 0.08, 0.95, 0.01)) + row("Align", segb("cs.align", [["left", "Left"], ["center", "Centre"], ["right", "Right"]]))
        + row("Highlight", `<span class="ed-inline-ctl">${toggle("cs.hl", "Highlight the spoken word")}${st.highlight ? color("cs.hlc") : ""}</span>`, "Colours the word being said (needs timed words from auto-captions)"));
  }
  const r3 = (v) => Math.round((+v || 0) * 1000) / 1000;

  function setCtl(el, v) {
    if (el.classList.contains("toggle")) el.setAttribute("aria-checked", String(!!v));
    else if (el.classList.contains("ed-chip")) el.setAttribute("aria-pressed", String(!!v));
    else if (el.classList.contains("seg")) $$(".seg-btn", el).forEach(b => b.classList.toggle("on", b.dataset.v === String(v)));
    else if (el.type === "color") { if (/^#[0-9a-f]{6}$/i.test(v)) el.value = v; }
    else if (el.type === "number") { el.value = typeof v === "number" ? String(Math.round(v * 1000) / 1000) : v; }
    else el.value = v;
  }
  function refreshInspectorValues() {
    const box = $("#edInsp"); if (!box) return;
    for (const el of $$("[data-b]", box)) {
      if (el === document.activeElement) continue;
      const b = B[el.dataset.b]; if (!b) continue;
      try { setCtl(el, b.get()); } catch {}
    }
    for (const el of $$("[data-show]", box)) { const b = B[el.dataset.show]; if (b) el.textContent = b.get() + " dB"; }
    if (SC) SC.paintRangeFills(box);
  }
  function wireInspector(box) {
    for (const el of $$("[data-b]", box)) {
      const b = B[el.dataset.b]; if (!b) continue;
      if (el.classList.contains("toggle")) el.addEventListener("click", () => { const v = el.getAttribute("aria-checked") !== "true"; el.setAttribute("aria-checked", String(v)); b.set(v); });
      else if (el.classList.contains("ed-chip")) el.addEventListener("click", () => { const v = el.getAttribute("aria-pressed") !== "true"; el.setAttribute("aria-pressed", String(v)); b.set(v); });
      else if (el.classList.contains("seg")) el.addEventListener("click", (e) => { const s = e.target.closest(".seg-btn"); if (!s) return; setCtl(el, s.dataset.v); b.set(s.dataset.v); });
      else if (el.type === "range") {
        el.addEventListener("input", () => { b.set(el.value, true); if (SC) SC.paintRangeFills(el.parentNode); });
      } else if (el.type === "color") {
        let t = 0; el.addEventListener("input", () => { clearTimeout(t); t = setTimeout(() => b.set(el.value, true), 40); });
      } else if (el.tagName === "TEXTAREA") {
        let t = 0; el.addEventListener("input", () => { clearTimeout(t); t = setTimeout(() => b.set(el.value, true), 250); });
        el.addEventListener("keydown", (e) => e.stopPropagation());
      } else {
        el.addEventListener("change", () => b.set(el.value));
        el.addEventListener("keydown", (e) => { e.stopPropagation(); if (e.key === "Enter") el.blur(); if (e.key === "Escape") { setCtl(el, b.get()); el.blur(); } });
      }
    }
    for (const s of $$("details.ed-sec > summary", box)) s.addEventListener("click", () => { const d = s.parentNode; _secOpen.set(d.dataset.sec, !d.open); });   // only what the user opens / closes
    if (!box._wired) { box._wired = true; box.addEventListener("click", onInspClick); }
  }
  async function onInspClick(e) {
    const t = e.target.closest("button"); if (!t) return;
    const it = selOne(), ids = [...E.sel];
    if (t.dataset.layout) { layout(t.dataset.layout); return; }
    if (t.dataset.mkEdit) { const m = (E.P.markers || []).find(x => x.id === t.dataset.mkEdit); if (m) E.editMarker(m); return; }
    if (t.dataset.kfAdd && it) { const lt = Math.max(0, Math.min(it.dur, pv.now() - it.start)), g = E.geom(it, lt, "main"); const p = t.dataset.kfAdd; E.apply({ op: "set_keyframe", id: it.id, prop: p, t: lt, value: p === "opacity" ? g.opacity : p === "box" ? g.box : g.crop, ease: ui.kfEase }, "Keyframe"); return; }
    if (t.dataset.kfGo && it) { pv.seek(it.start + +t.dataset.kfGo); return; }
    if (t.dataset.kfDel && it) { const [p, kt] = t.dataset.kfDel.split("|"); E.apply({ op: "delete_keyframe", id: it.id, prop: p, t: +kt }, "Delete keyframe"); return; }
    if (t.dataset.rampDel != null && it) { const ramp = (it.ramp || []).filter((_, i) => i !== +t.dataset.rampDel); upd(it.id, { ramp: ramp.length ? ramp : null }, "Speed ramp"); return; }
    if (t.dataset.fxAdd && it) {
      const ty = t.dataset.fxAdd, d = FX_DEF[ty].dur;
      const lt = Math.max(0, Math.min(Math.max(0, it.dur - Math.min(d, it.dur)), pv.now() - it.start));
      upd(it.id, { fx: (it.fx || []).concat([Object.assign({ type: ty, t: r3(lt) }, FX_DEF[ty])]) }, FX_LABEL[ty]);
      return;
    }
    if (t.dataset.fxDel != null && it) { setFx(it, +t.dataset.fxDel, null, "Remove effect"); return; }
    if (t.dataset.fxGo != null && it) { const f = (it.fx || [])[+t.dataset.fxGo]; if (f) pv.seek(E.snapFrame(it.start + Math.max(0, +f.t || 0))); return; }
    if (t.dataset.cnkDel != null && it) { const ks = ((it.text.counter || {}).keys || []).filter((_, i) => i !== +t.dataset.cnkDel); upd(it.id, { text: { counter: { keys: ks } } }, "Counter keys"); return; }
    switch (t.dataset.act) {
      case "del": if (ids.length) E.apply({ op: "delete_items", ids }); break;
      case "dup": if (ids.length) E.apply({ op: "duplicate_items", ids }, "Duplicate"); break;
      case "split": splitAtPlayhead(); break;
      case "del-marker": if (E.selMarker) { E.apply({ op: "delete_marker", id: E.selMarker }); E.selMarker = null; } break;
      case "gen-caps": E.generateCaptions(it && E.kind(it) === "video" ? it : capItem(), ui.capSrc); break;
      case "cap-cancel": E.cancelCaptions(); break;
      case "crop": ui.crop = !ui.crop; renderOverlay(); renderInspector(); break;
      case "crop-dlg": if (it && E.openCropDialog) E.openCropDialog(it); break;
      case "crop-reset": if (it) commitGeom(it, "crop", { x: 0, y: 0, w: 1, h: 1 }, Math.max(0, pv.now() - it.start)); break;
      case "phone-two": if (it) { const r = await E.apply({ op: "phone_layout", id: it.id }, "Phone layout"); if (r && r.ok) setVariant("phone"); } break;
      case "phone-edit": setVariant("phone"); break;
      case "phone-reset": if (it) upd(it.id, { variants: { phone: { box: null, crop: null, fit: null } } }, "Reset phone layout"); break;
      case "ramp-add": if (it) { const lt = Math.max(0, Math.min(it.dur, pv.now() - it.start)); const ramp = (it.ramp || []).concat([{ t: r3(lt), v: r3(E.speedAt(it, lt)), ease: "inout" }]); if (!it.ramp || !it.ramp.length) ramp.unshift({ t: 0, v: it.speed || 1, ease: "linear" }); upd(it.id, { ramp: ramp.sort((a, b) => a.t - b.t) }, "Speed ramp"); } break;
      case "ramp-slowmid": if (it) { const d = it.dur, s = it.speed || 1; upd(it.id, { ramp: [{ t: 0, v: s, ease: "linear" }, { t: r3(d * 0.35), v: s, ease: "linear" }, { t: r3(d * 0.45), v: 0.3, ease: "inout" }, { t: r3(d * 0.65), v: 0.3, ease: "linear" }, { t: r3(d * 0.75), v: s, ease: "inout" }], interp: it.interp && it.interp !== "none" ? it.interp : "blend" }, "Slow-mo moment"); } break;
      case "ramp-clear": if (it) upd(it.id, { ramp: null }, "Clear ramp"); break;
      case "col-reset": if (it) upd(it.id, { color: null }, "Reset colour"); break;
      case "freeze": if (it) freezeAt(it); break;
      case "lt-style": if (it) upd(it.id, LOWER_THIRD_STYLE(it), "Lower third style"); break;
      case "cnk-add": if (it) {
        const lt = r3(Math.max(0, Math.min(it.dur, pv.now() - it.start))), cv = E.fx.counterValue(it.text, lt, it.start, E.P.markers);
        const ks = ((it.text.counter || {}).keys || []).filter(k => Math.abs(k.t - lt) > 0.01).concat([{ t: lt, v: Math.round((cv || 0) * 1000) / 1000, ease: "linear" }]).sort((a, b) => a.t - b.t);
        upd(it.id, { text: { counter: { keys: ks } } }, "Counter key");
      } break;
      case "zoom-in": if (it) { const g = E.geom(it, 0, "main"); const c0 = g.crop, c1 = shrink(c0, 0.8); E.apply([{ op: "delete_keyframe", id: it.id, prop: "crop" }, { op: "set_keyframe", id: it.id, prop: "crop", t: 0, value: c0, ease: "linear" }, { op: "set_keyframe", id: it.id, prop: "crop", t: it.dur, value: c1, ease: "inout" }].slice(it.kf && it.kf.crop ? 0 : 1), "Zoom in"); } break;
      case "zoom-punch": if (it) { const lt = Math.max(0, Math.min(it.dur - 0.3, pv.now() - it.start)); const g = E.geom(it, lt, "main"); E.apply([{ op: "set_keyframe", id: it.id, prop: "crop", t: r3(lt), value: g.crop, ease: "linear" }, { op: "set_keyframe", id: it.id, prop: "crop", t: r3(Math.min(it.dur, lt + 0.25)), value: shrink(g.crop, 0.7), ease: "out" }], "Punch in"); } break;
      case "cap-add": if (it) E.apply({ op: "add_caption", track: it.__cap, start: r3(E.end(it)), dur: 2.5, text: "" }, "Add caption").then(r => E.whenCreated(r)).then(ids => { if (ids.length) { E.sel = new Set(ids); E.emitSel(); } }); break;
    }
  }
  const shrink = (c, f) => { const w = c.w * f, h = c.h * f; return { x: r4(c.x + (c.w - w) / 2), y: r4(c.y + (c.h - h) / 2), w: r4(w), h: r4(h) }; };
  E.focusSection = (id, focus) => {
    const s = $(`.ed-insp [data-sec="${id}"]`); if (!s) return;
    s.open = true; s.scrollIntoView({ block: "nearest", behavior: "smooth" });
    if (focus) { const f = s.querySelector("textarea, input, select"); f && f.focus(); }
  };

  // ── edit commands ──
  function splitAtPlayhead() {
    const T = E.snapFrame(pv.now());
    const targets = splitTargets();
    if (!targets.length) { E.toast("Split", "Nothing under the playhead to split."); return; }
    E.apply(targets.map(i => ({ op: "split_item", id: i.id, t: T })), "Split");
  }
  function nudge(frames) {
    const ids = [...E.sel]; if (!ids.length) return;
    const dt = frames / E.fps();
    E.apply(ids.map(id => { const i = E.item(id); return { op: "move_item", id, start: Math.max(0, r4(i.start + dt)) }; }), "Nudge", "nudge:" + ids.join(","));
  }

  // ── export / share / queue ──
  function exportChoices() {
    const c = E.P.canvas;
    const vids = E.items().filter(i => E.kind(i) === "video");
    const srcFps = vids.length ? Math.max(...vids.map(i => +i.srcFps || 0)) : 0;
    const maxFps = Math.round(Math.min(+c.fps || 60, srcFps > 0 ? srcFps : 1e9));
    const res = [{ v: 0, label: "Canvas (" + c.h + "p)" }];
    for (const h of [2160, 1440, 1080, 720]) if (h < c.h) res.push({ v: h, label: h + "p" });
    const fps = [{ v: 0, label: "Source (" + maxFps + ")" }];
    for (const f of [120, 60, 30]) if (f < maxFps) fps.push({ v: f, label: String(f) });
    return { res, fps, maxFps };
  }
  function openExport() {
    if (!E.P || E.duration() <= 0) { E.toast("Export", "The project is empty. Add a clip first."); return; }
    const st = (SC && SC.state.settings && SC.state.settings.editorExport) || {};
    const ch = exportChoices();
    const lo = E.P.output.loudness || { on: true, lufs: -14 };
    const sel = {
      format: ["mp4", "mov", "mkv"].includes(st.format) ? st.format : "mp4", codec: st.codec === "hevc" ? "hevc" : "h264",
      height: ch.res.some(r => r.v === st.height) ? st.height : 0, fps: ch.fps.some(f => f.v === st.fps) ? st.fps : 0,
      phone: E.hasPhone() || !!st.phone, mode: (E.P.output.phone || {}).mode || "crop", loud: !!lo.on, path: "",
    };
    const seg = (key, items) => `<div class="exp-seg" data-key="${key}">` + items.map(it => `<button class="share-opt${String(it.v) === String(sel[key]) ? " on" : ""}" data-v="${it.v}">${esc(it.label)}</button>`).join("") + `</div>`;
    const sw = (k, label, tip) => `<label class="track-sw ed-exp-sw" data-k="${k}" title="${esc(tip || "")}"><button class="toggle" role="switch" aria-checked="${!!sel[k]}"></button>${label}</label>`;
    const ov = modal("Export project", `<div class="confirm-body">${esc(E.P.name || "Project")} · ${E.fmt(E.duration())} · ${E.P.canvas.w}×${E.P.canvas.h}</div>`
      + `<div class="exp-grid">`
      + `<span class="exp-lbl">Format</span>` + seg("format", [{ v: "mp4", label: "MP4" }, { v: "mov", label: "MOV" }, { v: "mkv", label: "MKV" }])
      + `<span class="exp-lbl">Codec</span>` + seg("codec", [{ v: "h264", label: "H.264" }, { v: "hevc", label: "HEVC" }])
      + `<span class="exp-lbl">Resolution</span>` + seg("height", ch.res)
      + `<span class="exp-lbl">FPS</span>` + seg("fps", ch.fps)
      + `</div>`
      + `<div class="ed-exp-opts">${sw("loud", "Level loudness to " + (lo.lufs || -14) + " LUFS", "Same loudness as YouTube / Spotify")}${sw("phone", "Also make a phone version (9:16)", "A second file for TikTok / Shorts / Reels")}</div>`
      + `<div class="ed-exp-phone" ${sel.phone ? "" : "hidden"}><span class="exp-lbl">Phone: wide clips</span>` + seg("mode", [{ v: "crop", label: "Crop to 9:16" }, { v: "blur", label: "Blurred fill" }]) + `</div>`
      + `<div class="ed-exp-path"><span class="exp-lbl">Save to</span><span class="ed-exp-file" id="edExpFile">Videos\\Sparta Clips\\Exports</span><button class="tiny-btn" id="edExpBrowse">Choose…</button></div>`
      + `<div class="exp-note" id="edExpNote"></div>`,
      [["Cancel", "", null], ["Export", "primary", () => {
        if (SC) { SC.state.settings.editorExport = { format: sel.format, codec: sel.codec, height: sel.height, fps: sel.fps, phone: sel.phone }; SC.save(); }
        const ops = [];
        if (sel.loud !== !!lo.on) ops.push({ op: "set_project", set: { output: { loudness: { on: sel.loud, lufs: lo.lufs || -14 } } } });
        if (sel.phone && sel.mode !== ((E.P.output.phone || {}).mode || "crop")) ops.push({ op: "set_project", set: { output: { phone: { mode: sel.mode } } } });
        const go = () => runExport({ container: sel.format, codec: sel.codec, height: sel.height, fps: sel.fps || ch.maxFps, phone: sel.phone, path: sel.path || undefined });
        if (ops.length) E.apply(ops, "Export settings").then(go); else go();
      }]], "export-box ed-export");
    const note = $("#edExpNote", ov);
    const refresh = () => {
      $(".ed-exp-phone", ov).hidden = !sel.phone;
      note.textContent = (sel.codec === "hevc" ? "HEVC files are about half the size; some older players can't open them. " : "") + (sel.phone ? "One render makes both: the phone version is saved next to it as “….phone." + sel.format + "”." : "");
    };
    $$(".exp-seg", ov).forEach(s => s.addEventListener("click", (e) => {
      const b = e.target.closest(".share-opt"); if (!b) return;
      const k = s.dataset.key; sel[k] = (k === "height" || k === "fps") ? (b.dataset.v | 0) : b.dataset.v;
      $$(".share-opt", s).forEach(x => x.classList.toggle("on", x === b));
      if (k === "format" && sel.path) sel.path = sel.path.replace(/\.[^.\\/]+$/, "." + sel.format), $("#edExpFile", ov).textContent = sel.path;
      refresh();
    }));
    $$(".ed-exp-sw", ov).forEach(l => l.addEventListener("click", (e) => { e.preventDefault(); const k = l.dataset.k; sel[k] = !sel[k]; $(".toggle", l).setAttribute("aria-checked", String(sel[k])); refresh(); }));
    $("#edExpBrowse", ov).addEventListener("click", () => {
      if (!E.native) return;
      const FILTERS = { mp4: "MP4 video (*.mp4)|*.mp4", mov: "QuickTime movie (*.mov)|*.mov", mkv: "Matroska video (*.mkv)|*.mkv" };
      window.onSaveFilePicked = (p) => { window.onSaveFilePicked = null; if (p) { sel.path = p; $("#edExpFile", ov).textContent = p; } };
      E.bridge().PickSaveFile((E.P.name || "Project").replace(/[\\/:*?"<>|]+/g, "_") + "." + sel.format, FILTERS[sel.format]);
    });
    refresh();
  }
  async function runExport(opts) {
    pv.pause();
    const j = await E.call("EditorExport", JSON.stringify(opts));
    if (!j || j.error) { E.toast("Export failed", (j && j.error) || "Could not start the export."); return null; }
    E.toast("Export queued", "Rendering in the background. See the progress pill and the Queue.");
    return j;
  }
  let _shareJob = null;
  async function shareToDiscord() {
    if (!E.P || E.duration() <= 0) { E.toast("Share", "The project is empty. Add a clip first."); return; }
    const h = Math.min(1080, E.P.canvas.h);
    const j = await runExport({ kind: "share", toLibrary: true, container: "mp4", codec: "h264", height: h, fps: Math.min(60, exportChoices().maxFps) });
    if (j) { _shareJob = j.id; E.toast("Preparing to share", "Rendering the project first. The Discord share opens when it's ready."); }
  }
  let _jobs = [];
  function onJobs(list) {
    if (!Array.isArray(list)) return;
    const prev = new Map(_jobs.map(j => [j.id, j.state]));
    _jobs = list;
    const active = list.filter(j => j.state === "running" || j.state === "queued").length;
    const n = $("#edQueueN"); if (n) { n.hidden = !active; n.textContent = active; }
    for (const j of list) {
      const was = prev.get(j.id);
      if (j.state === "done" && was && was !== "done") {
        if (j.id === _shareJob) { _shareJob = null; openShareFor(j.outputs[0]); }
        else E.toast("Export finished", (j.outputs || []).map(E.fileName).join(" + "));
      }
      if (j.state === "failed" && was && was !== "failed") E.toast("Export failed", j.error || "See the log.");
    }
    if (_queueEl) renderQueue();
  }
  function openShareFor(path) {
    if (!path || !SC) return;
    const name = E.fileName(path);
    SC.requestClips();
    let tries = 0;
    const wait = () => { if (SC.clip(name)) { SC.openSharePopup(name); return; } if (++tries < 40) setTimeout(wait, 250); else E.toast("Share", "The video is in the gallery under Edited. Share it from there."); };
    setTimeout(wait, 200);
  }
  let _queueEl = null;
  function toggleQueue(anchor) {
    if (_queueEl) { closeQueue(); return; }
    _queueEl = document.createElement("div"); _queueEl.className = "ed-queue";
    document.body.appendChild(_queueEl);
    const r = anchor.getBoundingClientRect();
    _queueEl.style.top = (r.bottom + 6) + "px"; _queueEl.style.right = Math.max(8, innerWidth - r.right) + "px";
    renderQueue();
    E.call("EditorJobList").then(l => l && onJobs(l));
    setTimeout(() => document.addEventListener("pointerdown", qOutside, true), 0);
  }
  function qOutside(e) { if (_queueEl && !_queueEl.contains(e.target) && !e.target.closest("#edQueueBtn")) closeQueue(); }
  function closeQueue() { if (_queueEl) { _queueEl.remove(); _queueEl = null; document.removeEventListener("pointerdown", qOutside, true); } }
  function renderQueue() {
    if (!_queueEl) return;
    const list = _jobs.slice().reverse();
    const active = (j) => j.state === "running" || j.state === "queued";
    const STATE = { queued: "Waiting", done: "Done", failed: "Failed", cancelled: "Cancelled" };
    const files = (j) => (j.outputs && j.outputs.length ? j.outputs : (j.planned && j.planned.length ? j.planned : [j.opts && j.opts.path].filter(Boolean)));
    const xIco = svg('<path d="M6 6l12 12M18 6L6 18"/>', 12);
    _queueEl.innerHTML = `<div class="ed-q-h"><span class="ed-q-title">Render queue</span>${list.some(j => !active(j)) ? `<button class="ed-mini" data-q="clear">Clear finished</button>` : ""}</div>`
      + `<div class="ed-q-list">` + (list.length ? list.map(j => {
        const pct = Math.floor((j.progress || 0) * 100);
        const part = j.state === "running" && j.opts && j.opts.phone ? (j.current === "phone" ? "Phone version · " : "PC version · ") : "";
        const status = j.state === "running" ? part + pct + "%" : (STATE[j.state] || j.state);
        return `<div class="ed-q-row ${esc(j.state)}" data-id="${esc(j.id)}"><div class="ed-q-top"><span class="ed-q-l" title="${esc(j.label)}">${esc(j.label)}</span><span class="ed-q-s">${esc(status)}</span>`
          + (active(j) ? "" : `<button class="ed-q-x" data-q="remove" data-id="${esc(j.id)}" title="Remove from the list (the file stays)" aria-label="Remove from the list">${xIco}</button>`) + `</div>`
          + (j.state === "running" ? `<div class="ed-q-bar"><div style="width:${((j.progress || 0) * 100).toFixed(1)}%"></div></div>` : "")
          + `<div class="ed-q-sub">${files(j).map(p => `<span class="ed-q-f" title="${esc(p)}">${esc(E.fileName(p))}</span>`).join("")}</div>`
          + `<div class="ed-q-meta">${[j.encoder ? "Encoder: " + j.encoder : "", j.error ? j.error : ""].filter(Boolean).map(esc).join(" · ")}</div>`
          + `<div class="ed-q-act">${active(j) ? `<button class="ed-mini" data-q="cancel" data-id="${esc(j.id)}">Cancel</button>` : ""}${j.state === "done" && j.outputs && j.outputs[0] ? `<button class="ed-mini" data-q="show" data-p="${esc(j.outputs[0])}">Show in folder</button>` : ""}</div></div>`;
      }).join("") : `<div class="ed-bin-empty">No exports yet. Export adds a job here; you can keep editing while it renders.</div>`) + `</div>`;
    $$("[data-q]", _queueEl).forEach(b => b.addEventListener("click", () => {
      const q = b.dataset.q;
      if (q === "clear") E.call("EditorClearJobs");
      if (q === "cancel") E.call("EditorCancelJob", b.dataset.id);
      if (q === "remove") E.call("EditorRemoveJob", b.dataset.id);
      if (q === "show") E.bridge() && E.bridge().RevealFile(b.dataset.p);
    }));
  }

  // ── control API (remote commands from an AI app over MCP) ──
  async function onRemote(cmd) {
    if (!cmd) return;
    try {
      switch (cmd.cmd) {
        case "show": if (SC && SC.view !== "editor") SC.showView("editor"); break;
        case "seek": if (SC && SC.view !== "editor") SC.showView("editor"); pv.seek(+cmd.t || 0); tl.reveal(E.t); break;
        case "play": if (SC && SC.view !== "editor") SC.showView("editor"); pv.play(); break;
        case "pause": pv.pause(); break;
        case "snapshot": {
          const r = await pv.snapshot(+cmd.t || 0, +cmd.width || 1280, cmd.variant || "main");
          E.native && E.bridge().EditorRemoteReply(cmd.reqId, JSON.stringify(r));
          break;
        }
        case "previewRendered": if (cmd.path && E.native) { const u = await E.call("EditorMediaUrl", cmd.path); onPreviewRendered(u, +cmd.t0, +cmd.t1); } break;
      }
    } catch (e) { console.error(e); if (cmd.reqId && E.native) E.bridge().EditorRemoteReply(cmd.reqId, JSON.stringify({ error: String(e) })); }
  }

  // ── settings: "Allow AI to control the editor" ──
  async function wireSettings() {
    const tg = $("#toggleEditorControl"), cfg = $("#ctlConfigBtn"), hint = $("#ctlHint");
    if (!tg || tg._wired) return; tg._wired = true;
    const base = hint ? hint.textContent : "";
    const paint = (info) => {
      const on = !!(info && info.enabled);
      tg.setAttribute("aria-checked", String(on)); if (cfg) cfg.hidden = !on;
      if (hint) hint.textContent = on && info.url ? "On. Your AI app can connect over MCP at " + info.url + " with the token in control.json (Show setup file). Turn off to stop it." : base;
    };
    paint(E.native ? await E.call("EditorControlInfo") : null);
    tg.addEventListener("click", async () => { const on = tg.getAttribute("aria-checked") !== "true"; const info = await E.call("SetEditorControl", on ? "true" : "false"); paint(info); if (on && info && info.enabled) E.toast("AI control on", "Listening on " + info.url + " (this PC only)."); });
    if (cfg) cfg.addEventListener("click", () => E.call("EditorOpenControlConfig"));
  }

  // ── keyboard ──
  function shortcutsHtml() {
    const k = [[["Space"], "Play / pause"], [["J", "K", "L"], "Back 1 s · pause · play"], [["←", "→"], "One frame (Shift: 1 s)"], [["↑", "↓"], "Previous / next edit point"], [["Home", "End"], "Start / end"],
      [["S"], "Split at the playhead (also Ctrl+B)"], [["Del"], "Delete the selection"], [["Shift+Del"], "Ripple delete (close the gap)"], [["Ctrl+D"], "Duplicate"], [["Ctrl+Z", "Ctrl+Y"], "Undo / redo"], [["Ctrl+A"], "Select all"],
      [["Ctrl+←", "Ctrl+→"], "Nudge one frame (Shift: 10)"], [["V", "C"], "Select / razor tool"], [["N"], "Snapping (Alt: off while dragging)"], [["M"], "Marker at the playhead"], [["T"], "Add text"], [["Ctrl+V"], "Paste a copied picture (a sticker over a video)"],
      [["Shift+K"], "Keyframe the position"], [["P"], "Main / phone preview"], [["F"], "Fullscreen preview (Esc leaves)"], [["G"], "Safe area and grid"], [["Ctrl+=", "Ctrl+−"], "Zoom the timeline (also Ctrl+wheel)"], [["Shift+Z"], "Fit the project"],
      [["Drag"], "On empty timeline space: move along the timeline (a flick glides)"], [["Space+drag"], "Move along the timeline from anywhere (also middle-drag, wheel)"],
      [["Shift+drag"], "Select items with a box (Ctrl+Shift adds)"], [["Hold"], "On the ruler or playhead: zooms in for frame-accurate placement; drag lower for finer moves"],
      [["Ctrl+drag"], "On a clip in the preview: move the picture inside its box"], [["Wheel"], "On the selected clip in the preview: zoom the picture in its box"],
      [["Ctrl+E"], "Export"], [["Esc"], "Clear the selection / stop cropping"]];
    return `<table class="ed-keys"><tbody>` + k.map(([keys, d]) => `<tr><th scope="row">${keys.map(x => `<kbd>${esc(x)}</kbd>`).join("")}</th><td>${esc(d)}</td></tr>`).join("") + `</tbody></table>`;
  }
  function showShortcuts() { modal("Keyboard shortcuts", shortcutsHtml(), [["Close", "primary", null]]); }
  function onKey(e) {
    if (!visible) {
      // "E" from the gallery opens the editor
      if (SC && (SC.view === "gallery" || SC.view === "clips") && !document.querySelector("#clipPage:not([hidden])") &&(e.key === "e" || e.key === "E") && !e.ctrlKey && !e.altKey && !e.metaKey && !isTyping(e)) { e.preventDefault(); SC.showView("editor"); }
      return;
    }
    if (isTyping(e) || document.querySelector(".confirm-ov")) return;
    const k = e.key, ctrl = e.ctrlKey || e.metaKey, shift = e.shiftKey;
    if (k === "Escape" && $("#edDrop")) { E.dragMedia = null; E.clearStageDrop(); tl.dropGhost = null; tl.invalidate(); e.preventDefault(); e.stopPropagation(); return; }
    let handled = true;
    if ((k === "f" || k === "F") && !ctrl && !e.altKey) { if (!e.repeat) toggleFs(); e.preventDefault(); e.stopPropagation(); return; }
    if (isFs()) {
      // fullscreen is for watching: playback keys, P and Esc; editing keys wait until the editor is back
      if (k === "Escape") { toggleFs(false); e.preventDefault(); e.stopPropagation(); return; }
      if (ctrl || (shift && (k === "k" || k === "K")) || !(k === " " || "jklJKLpP".includes(k) && k.length === 1 || k === "ArrowLeft" || k === "ArrowRight" || k === "ArrowUp" || k === "ArrowDown" || k === "Home" || k === "End")) return;
    }
    if (ctrl && (k === "z" || k === "Z")) { shift ? E.redo() : E.undo(); }
    else if (ctrl && (k === "y" || k === "Y")) E.redo();
    else if (ctrl && (k === "d" || k === "D")) { if (E.sel.size) E.apply({ op: "duplicate_items", ids: [...E.sel] }, "Duplicate"); }
    else if (ctrl && (k === "a" || k === "A")) { E.sel = new Set(E.items().filter(i => { const t = E.track(i.track); return t && !t.locked; }).map(i => i.id)); E.emitSel(); }
    else if (ctrl && (k === "b" || k === "B")) splitAtPlayhead();
    else if (ctrl && (k === "e" || k === "E")) openExport();
    else if (ctrl && (k === "v" || k === "V") && !shift && !e.altKey) { if (!e.repeat) E.pasteImage(); }
    else if (ctrl && (k === "=" || k === "+")) tl.zoomBy(1.5);
    else if (ctrl && k === "-") tl.zoomBy(1 / 1.5);
    else if (ctrl && k === "ArrowLeft") nudge(shift ? -10 : -1);
    else if (ctrl && k === "ArrowRight") nudge(shift ? 10 : 1);
    else if (ctrl) handled = false;
    else if (k === " ") {
      // Space toggles playback at once; held down it is a pan key (Space+drag on the timeline), see onSpacePan
      if (!e.repeat) { _space = { playing: pv.playing, t: pv.now() }; pv.toggle(); }
      E.spaceHeld = true; tl.canvas && !tl.drag && (tl.canvas.style.cursor = "grab");
    }
    else if (k === "k" || k === "K") { if (shift) { const it = selOne(); it && E.addKeyframeAt(it); } else pv.pause(); }
    else if (k === "l" || k === "L") pv.play();
    else if (k === "j" || k === "J") { pv.pause(); pv.seek(Math.max(0, pv.now() - 1)); tl.reveal(E.t); }
    else if (k === "ArrowLeft") transport("prev", shift);
    else if (k === "ArrowRight") transport("next", shift);
    else if (k === "ArrowUp" || k === "ArrowDown") { const pts = editPoints(), T = pv.now(); const t = k === "ArrowUp" ? [...pts].reverse().find(p => p < T - 1e-3) : pts.find(p => p > T + 1e-3); if (t != null) { pv.pause(); pv.seek(t); tl.reveal(t); } }
    else if (k === "Home") transport("start");
    else if (k === "End") transport("end");
    else if (k === "s" || k === "S") splitAtPlayhead();
    else if ((k === "Delete" || k === "Backspace") && shift) rippleDelete();
    else if (k === "Delete" || k === "Backspace") deleteSel();
    else if (k === "g" || k === "G") toggleGrid();
    else if (k === "Escape") { if (ui.crop) { ui.crop = false; renderInspector(); renderOverlay(); } else { E.sel.clear(); E.selMarker = null; E.emitSel(); } closeMenu(); }
    else if (k === "v" || k === "V") tl.setTool("select");
    else if (k === "c" || k === "C") tl.setTool("razor");
    else if (k === "n" || k === "N") tl.setSnap(!tl.snap);
    else if (k === "m" || k === "M") E.apply({ op: "add_marker", t: E.snapFrame(pv.now()) }, "Add marker");
    else if (k === "t" || k === "T") E.addText();
    else if ((k === "z" || k === "Z") && shift) tl.fit(true);
    else if (k === "p" || k === "P") setVariant(E.variant === "phone" ? "main" : "phone");
    else if (k === "?") showShortcuts();
    else handled = false;
    if (handled) { e.preventDefault(); e.stopPropagation(); }
  }
  function isTyping(e) { const t = e.target; return t && (t.tagName === "INPUT" || t.tagName === "TEXTAREA" || t.tagName === "SELECT" || t.isContentEditable); }
  document.addEventListener("keydown", onKey, true);
  // Space held + drag = pan: the drag takes back the play / pause the key press started (and the playhead jump)
  let _space = null;
  E.onSpacePan = () => {
    const s = _space; _space = null; if (!s) return;
    if (pv.playing !== s.playing) { pv.toggle(); if (!s.playing) pv.seek(s.t); }
  };
  const spaceUp = (e) => { if (e.key !== " " && e.type !== "blur") return; if (!E.spaceHeld) return; E.spaceHeld = false; _space = null; if (tl.canvas && !tl.drag) tl.canvas.style.cursor = ""; };
  document.addEventListener("keyup", spaceUp, true);
  window.addEventListener("blur", spaceUp);

  // ── public ──
  window.SCEditor = {
    show() { visible = true; start().then(() => { fitStage(); tl.invalidate(); pv.invalidate(); renderBin(); wireSettings(); }); },
    hide() { visible = false; pv.pause(); closeMenu(); closeQueue(); },
    async openClip(name, info, vidIn, vidOut) {
      await start();
      if (E.items().length) { await E.call("EditorNewProject", E.P.canvas.preset || "21:9", (SC && SC.parseClip(name).game) || ""); }
      const ops = [];
      const inf = SC && SC.info(name);
      if (inf && inf.width && inf.height) {
        const a = inf.width / inf.height, best = [["21:9", 21 / 9], ["16:9", 16 / 9], ["4:3", 4 / 3], ["9:16", 9 / 16], ["1:1", 1]].sort((x, y) => Math.abs(x[1] - a) - Math.abs(y[1] - a))[0][0];
        ops.push({ op: "set_canvas", preset: best, h: best === E.P.canvas.preset ? E.P.canvas.h : undefined });
        if (inf.fps) ops.push({ op: "set_canvas", set: { fps: Math.round(inf.fps) } });
      }
      const item = { type: "video", clip: name, track: (firstTrack("video") || {}).id || "v1", start: 0, in: vidIn || 0 };
      if (vidOut > vidIn) item.dur = vidOut - vidIn;
      ops.push({ op: "add_item", item });
      if (!E.P.name || /^Project/.test(E.P.name)) ops.push({ op: "set_project", set: { name: (SC && SC.parseClip(name).game) || "Project" } });
      const r = await E.applyMedia(ops, "Add clip");
      await afterAdd(r);
      setTimeout(() => tl.fit(true), 50);
    },
    get ready() { return mounted && !!E.P; },
  };
  // Settings toggle wiring once the page is up (the settings view exists from the start)
  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", wireSettings); else setTimeout(wireSettings, 0);
  // browser preview (no app): open the editor directly
  if (!E.native && /[?&]editor\b/.test(location.search)) setTimeout(() => SC && SC.showView("editor"), 50);
})();
