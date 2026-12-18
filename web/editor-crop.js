// Sparta Clips editor: the "Crop and resize" pop-up. A friendlier way to set an item's crop (the part of the source
// it shows): a big frame with a crop rectangle, ratio chips, source-pixel fields, automatic black-bar removal
// (C# EditorBars), fill / fit, and apply to one clip, the selection or every clip from the same file (one undo step,
// the set_crop op). The preview behind shows the result live while the pop-up is open.
(() => {
  "use strict";
  const E = window.SCEd; if (!E) return;
  const pv = E.pv;
  const esc = (s) => String(s == null ? "" : s).replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
  const clamp = (v, a, b) => Math.max(a, Math.min(b, v));
  const r6 = (v) => Math.round(v * 1e6) / 1e6;
  const FULL = { x: 0, y: 0, w: 1, h: 1 };
  const RATIOS = [["free", "Free"], ["orig", "Original"], ["21:9", "21:9"], ["16:9", "16:9"], ["4:3", "4:3"], ["9:16", "9:16"], ["1:1", "1:1"], ["project", "Project"]];
  const isPic = (it) => it && (E.kind(it) === "video" || E.kind(it) === "image");

  // C# answers "Remove black bars" through window.onEditorBars(reqId, result)
  let _seq = 0; const _wait = new Map();
  window.onEditorBars = (id, res) => { const f = _wait.get(id); if (f) { _wait.delete(id); f(res); } };
  E.detectBars = (itemId) => {
    if (!E.native) return Promise.resolve({ found: false, error: "Needs the app" });
    const id = "b" + (++_seq);
    return new Promise((res) => { _wait.set(id, res); E.bridge().EditorDetectBars(itemId, id); setTimeout(() => { if (_wait.has(id)) { _wait.delete(id); res({ found: false, error: "Timed out" }); } }, 150000); });
  };

  /** Open the pop-up for a clip or photo. */
  E.openCropDialog = (it) => {
    if (!isPic(it) || document.querySelector(".ed-crop-dlg")) return;
    const id0 = it.id;
    const W = +it.srcW || 0, H = +it.srcH || 0;
    const st = {
      W: W || 1920, H: H || 1080, sizeKnown: W > 0 && H > 0,
      rect: Object.assign({}, it.crop || FULL), ratio: "free",
      fit: "cover", scope: "one", phone: false, applied: false, status: "", busy: false,
    };
    // the crop the item shows now (a keyframed crop: its value at the playhead)
    const T0 = pv.now();
    const lt0 = clamp(T0 - it.start, 0, it.dur);
    st.rect = Object.assign({}, E.geom(it, lt0, "main").crop || FULL);
    // the frame: the playhead when it is on the item, else the item's middle (the playhead follows the scrub)
    const inside = T0 >= it.start && T0 < E.end(it);
    let lt = inside ? T0 - it.start : it.dur / 2;
    if (!inside) pv.seek(E.snapFrame(it.start + lt));
    const sel = [...E.sel].map(E.item).filter(isPic);
    const sameSrc = E.items().filter(i => isPic(i) && i.src && i.src === it.src);
    const fmtT = (t) => E.fmt(Math.max(0, t));

    const body = `<div class="ed-cd">
      <div class="ed-cd-left">
        <div class="ed-cd-stagewrap"><div class="ed-cd-stage" id="edCdStage"><canvas id="edCdFrame"></canvas><div class="ed-cd-mask" id="edCdMask"></div>
          <div class="ed-cd-box" id="edCdBox"><div class="ed-thirds"></div>${["nw", "n", "ne", "e", "se", "s", "sw", "w"].map(h => `<div class="ed-h ed-h-${h}" data-h="${h}"></div>`).join("")}</div></div></div>
        <div class="ed-cd-scrub">
          <button class="ed-ico-btn" data-cd="prev" title="Back 1 s" aria-label="Back 1 second"><svg viewBox="0 0 24 24" width="15" height="15" fill="currentColor"><path d="M15 5l-8 7 8 7z"/></svg></button>
          <input type="range" class="ed-cd-range" id="edCdRange" min="0" max="1000" step="1" aria-label="Frame">
          <button class="ed-ico-btn" data-cd="next" title="Forward 1 s" aria-label="Forward 1 second"><svg viewBox="0 0 24 24" width="15" height="15" fill="currentColor"><path d="M9 5l8 7-8 7z"/></svg></button>
          <span class="ed-cd-time" id="edCdTime"></span>
        </div>
        <div class="ed-cd-result"><div class="ed-cd-lbl">Result <span class="ed-hint-inline">the preview, live</span></div><canvas id="edCdResult"></canvas></div>
      </div>
      <div class="ed-cd-right">
        <div class="ed-cd-lbl">Shape</div>
        <div class="ed-cd-ratios">${RATIOS.map(([k, l]) => `<button class="ed-chip" data-ratio="${k}" aria-pressed="${k === "free"}">${l}</button>`).join("")}</div>
        <div class="ed-cd-lbl">Crop <span class="ed-hint-inline">in source pixels</span></div>
        <div class="ed-cd-px">${["x", "y", "w", "h"].map(k => `<label class="ed-cd-f"><span>${k.toUpperCase()}</span><input class="ed-in" type="number" data-px="${k}" min="0" step="2"></label>`).join("")}</div>
        <div class="ed-cd-size" id="edCdSize"></div>
        <div class="ed-cd-bars"><button class="gal-btn" data-cd="bars" title="Find the black bars across the clip and crop them off">Remove black bars</button><span class="ed-cd-status" id="edCdStatus" role="status"></span><button class="gal-btn" data-cd="partial" hidden>Use them for all of it</button></div>
        <div class="ed-cd-lbl">After the crop</div>
        <div class="seg ed-seg ed-cd-fit"><button class="seg-btn" data-fit="cover" title="Scale the cropped picture to fill the item's box">Fill the frame</button><button class="seg-btn" data-fit="contain" title="Show the whole crop, with bars where the shapes differ">Fit</button></div>
        <div class="ed-cd-lbl">Apply to</div>
        <div class="ed-cd-scope">
          <label class="ed-cd-radio"><input type="radio" name="edCdScope" value="one" checked><span>This clip</span></label>
          <label class="ed-cd-radio"><input type="radio" name="edCdScope" value="sel"${sel.length > 1 ? "" : " disabled"}><span>All selected clips${sel.length > 1 ? ` (${sel.length})` : ""}</span></label>
          <label class="ed-cd-radio"><input type="radio" name="edCdScope" value="src"${sameSrc.length > 1 ? "" : " disabled"}><span>Every clip from this file${sameSrc.length > 1 ? ` (${sameSrc.length})` : ""}</span></label>
          <label class="ed-cd-radio ed-cd-check"><input type="checkbox" id="edCdPhone"><span>Also for the Phone version</span></label>
        </div>
        ${it.kf && it.kf.crop && it.kf.crop.length ? `<div class="ed-hint">This replaces the clip's crop keyframes.</div>` : ""}
      </div>
    </div>`;

    // ── live preview: provisional values on the items in scope (restored on cancel; the op lands on apply) ──
    const saved = new Map();   // item object -> its fields before
    function targets() {
      const ids = st.scope === "sel" ? sel.map(i => i.id) : st.scope === "src" ? sameSrc.map(i => i.id) : [id0];
      return [...new Set(ids)].map(E.item).filter(isPic);
    }
    function restore() {
      for (const [o, s] of saved) {
        for (const k of ["crop", "fit"]) { if (s[k] === undefined) delete o[k]; else o[k] = s[k]; }
        if (s.kf) o.kf = s.kf;
        if (o.variants || s.variants !== undefined) { if (s.variants === undefined) delete o.variants; else o.variants = s.variants; }
      }
      saved.clear();
    }
    function live() {
      restore();
      for (const o of targets()) {
        saved.set(o, { crop: o.crop, fit: o.fit, kf: o.kf, variants: o.variants });
        o.crop = Object.assign({}, st.rect); o.fit = st.fit;
        if (o.kf && o.kf.crop) { o.kf = Object.assign({}, o.kf); delete o.kf.crop; }
        if (st.phone) { o.variants = JSON.parse(JSON.stringify(o.variants || {})); o.variants.phone = Object.assign({}, o.variants.phone, { crop: Object.assign({}, st.rect), fit: st.fit }); }
      }
      pv.invalidate();
    }

    const ov = E.modal("Crop and resize", body, [
      ["Reset", "ed-cd-reset", () => { st.rect = Object.assign({}, FULL); setRatio("free"); st.status = ""; st.partial = null; paint(); live(); return false; }],
      ["Cancel", "", null],
      ["Apply", "primary", () => {
        st.applied = true; restore();
        const ids = targets().map(o => o.id);
        const op = { op: "set_crop", crop: { x: r6(st.rect.x), y: r6(st.rect.y), w: r6(st.rect.w), h: r6(st.rect.h) }, fit: st.fit, phone: st.phone };
        if (st.scope === "src" && it.src) op.src = it.src; else op.ids = ids;
        E.apply(op, ids.length > 1 ? "Crop " + ids.length + " clips" : "Crop");
      }],
    ], "ed-crop-dlg", { ovCls: "ed-crop-ov", onClose: () => { cancelAnimationFrame(raf); window.removeEventListener("resize", layout); if (!st.applied) { restore(); pv.invalidate(); } } });
    const $ = (s) => ov.querySelector(s), $$ = (s) => [...ov.querySelectorAll(s)];
    const stage = $("#edCdStage"), cv = $("#edCdFrame"), box = $("#edCdBox"), mask = $("#edCdMask");

    // ── the frame: the preview's own decoded picture of this item (full source, uncropped) ──
    let ownVid = null, ownImg = null, raf = 0;
    async function ensureOwn() {
      if (E.kind(it) === "image") { if (!ownImg) { ownImg = new Image(); ownImg.onload = () => { if (!st.sizeKnown) { st.W = ownImg.naturalWidth; st.H = ownImg.naturalHeight; st.sizeKnown = true; layout(); paint(); } }; ownImg.src = await E.mediaUrl(it.src); } return; }
      if (ownVid) return;
      ownVid = document.createElement("video"); ownVid.muted = true; ownVid.preload = "auto"; ownVid.playsInline = true;
      ownVid.src = (pv.clipSrcUrl && pv.clipSrcUrl(it)) || await E.mediaUrl(it.src);
      ownVid.addEventListener("loadedmetadata", () => { if (!st.sizeKnown && ownVid.videoWidth) { st.W = ownVid.videoWidth; st.H = ownVid.videoHeight; st.sizeKnown = true; layout(); paint(); } seekOwn(); });
    }
    function seekOwn() { if (ownVid && ownVid.readyState >= 1) { const want = E.srcTime(it, it.start + lt); if (Math.abs(ownVid.currentTime - want) > 0.02) ownVid.currentTime = want; } }
    function draw() {
      raf = requestAnimationFrame(draw);
      const ctx = cv.getContext("2d");
      const v = pv.videoEl && pv.videoEl(id0);
      const shared = v && v.readyState >= 2 && Math.abs(v.currentTime - E.srcTime(it, it.start + lt)) < 0.25 ? v : null;
      const src = E.kind(it) === "image" ? (ownImg && ownImg.complete ? ownImg : null) : shared || (ownVid && ownVid.readyState >= 2 ? ownVid : null);
      if (!shared && E.kind(it) === "video" && !ownVid) ensureOwn();
      const res = $("#edCdResult"), main = document.querySelector("#edCanvas");
      if (res && main && main.width > 1) res.getContext("2d").drawImage(main, 0, 0, res.width, res.height);
      if (!src) return;
      if (src === ownVid) seekOwn();
      ctx.drawImage(src, 0, 0, cv.width, cv.height);
    }
    function layout() {
      const left = $(".ed-cd-left"); if (!left) return;
      const maxW = left.clientWidth - 20, maxH = Math.max(160, Math.min(window.innerHeight - 400, 620));
      let w = maxW, h = w * st.H / st.W;
      if (h > maxH) { h = maxH; w = h * st.W / st.H; }
      stage.style.width = Math.round(w) + "px"; stage.style.height = Math.round(h) + "px";
      const dpr = window.devicePixelRatio || 1;
      cv.width = Math.max(2, Math.round(w * dpr)); cv.height = Math.max(2, Math.round(h * dpr));
      const res = $("#edCdResult"), cs = E.canvasSize(E.variant);
      if (res) {
        let rh = 120, rw = rh * cs.w / cs.h; if (rw > Math.min(maxW, 380)) { rw = Math.min(maxW, 380); rh = rw * cs.h / cs.w; }
        res.style.width = Math.round(rw) + "px"; res.style.height = Math.round(rh) + "px";
        res.width = Math.max(2, Math.round(rw * dpr)); res.height = Math.max(2, Math.round(rh * dpr));
      }
      paint();
    }

    // ── rect <-> UI ──
    function aspect() {   // the locked shape in SOURCE pixels (w / h), or 0 = free
      const r = st.ratio;
      if (r === "free") return 0;
      if (r === "orig") return st.W / st.H;
      if (r === "project") { const c = E.canvasSize("main"); return c.w / c.h; }
      const [a, b] = r.split(":").map(Number); return a / b;
    }
    /** The biggest rect of shape A (source px) inside r, centred on it. */
    function fitAspect(r, A) {
      const wpx = r.w * st.W, hpx = r.h * st.H;
      let nw = wpx, nh = wpx / A; if (nh > hpx) { nh = hpx; nw = hpx * A; }
      const w = nw / st.W, h = nh / st.H;
      return { x: r.x + (r.w - w) / 2, y: r.y + (r.h - h) / 2, w, h };
    }
    function setRatio(k) {
      st.ratio = k;
      $$("[data-ratio]").forEach(b => b.setAttribute("aria-pressed", String(b.dataset.ratio === k)));
      const A = aspect(); if (A) st.rect = fitAspect(st.rect, A);
    }
    function paint() {
      const r = st.rect, w = stage.clientWidth, h = stage.clientHeight;
      const L = r.x * w, T = r.y * h, R = (r.x + r.w) * w, B = (r.y + r.h) * h;
      box.style.left = L + "px"; box.style.top = T + "px"; box.style.width = (R - L) + "px"; box.style.height = (B - T) + "px";
      mask.style.clipPath = `polygon(0 0,100% 0,100% 100%,0 100%,0 0,${L}px ${T}px,${L}px ${B}px,${R}px ${B}px,${R}px ${T}px,${L}px ${T}px)`;
      const px = toPx(r);
      for (const k of ["x", "y", "w", "h"]) { const el = $(`[data-px="${k}"]`); if (el && document.activeElement !== el) el.value = px[k]; }
      $("#edCdSize").textContent = `${st.W} × ${st.H}  →  ${px.w} × ${px.h}`;
      $$("[data-fit]").forEach(b => b.classList.toggle("on", b.dataset.fit === st.fit));
      $("#edCdStatus").textContent = st.status;
      $("[data-cd=partial]").hidden = !st.partial;
      const range = $("#edCdRange"); if (document.activeElement !== range) range.value = String(Math.round(lt / Math.max(1e-6, it.dur) * 1000));
      $("#edCdTime").textContent = fmtT(lt) + " / " + fmtT(it.dur);
    }
    function toPx(r) { return { x: Math.round(r.x * st.W), y: Math.round(r.y * st.H), w: Math.round(r.w * st.W), h: Math.round(r.h * st.H) }; }
    function norm(r) {
      const minW = 16 / st.W, minH = 16 / st.H;
      let { x, y, w, h } = r;
      w = clamp(w, minW, 1); h = clamp(h, minH, 1);
      x = clamp(x, 0, 1 - w); y = clamp(y, 0, 1 - h);
      return { x, y, w, h };
    }
    function commit() { st.rect = norm(st.rect); paint(); live(); }

    // ── drag: move inside, resize on the handles; Shift (or a shape chip) keeps the ratio ──
    box.addEventListener("pointerdown", (e) => {
      if (e.button !== 0) return;
      e.preventDefault(); e.stopPropagation();
      const hdl = e.target.dataset.h || "move";
      const s = Object.assign({}, st.rect), sx = e.clientX, sy = e.clientY, sw = stage.clientWidth, sh = stage.clientHeight;
      const A0 = s.w * st.W / (s.h * st.H);
      box.setPointerCapture(e.pointerId);
      const mv = (ev) => {
        const dx = (ev.clientX - sx) / sw, dy = (ev.clientY - sy) / sh;
        if (hdl === "move") { st.rect = { x: clamp(s.x + dx, 0, 1 - s.w), y: clamp(s.y + dy, 0, 1 - s.h), w: s.w, h: s.h }; paint(); live(); return; }
        const A = aspect() || (ev.shiftKey ? A0 : 0);
        st.rect = resize(s, hdl, dx, dy, A); paint(); live();
      };
      const up = () => { box.removeEventListener("pointermove", mv); box.removeEventListener("pointerup", up); box.removeEventListener("pointercancel", up); commit(); };
      box.addEventListener("pointermove", mv); box.addEventListener("pointerup", up); box.addEventListener("pointercancel", up);
    });
    function resize(s, h, dx, dy, A) {
      const minW = 16 / st.W, minH = 16 / st.H;
      let x0 = s.x, y0 = s.y, x1 = s.x + s.w, y1 = s.y + s.h;
      if (h.includes("w")) x0 = clamp(x0 + dx, 0, x1 - minW);
      if (h.includes("e")) x1 = clamp(x1 + dx, x0 + minW, 1);
      if (h.includes("n")) y0 = clamp(y0 + dy, 0, y1 - minH);
      if (h.includes("s")) y1 = clamp(y1 + dy, y0 + minH, 1);
      if (!A) return { x: x0, y: y0, w: x1 - x0, h: y1 - y0 };
      const k = st.W / st.H;   // normalized h = normalized w * k / A
      let w = x1 - x0, hh = y1 - y0;
      const horiz = h === "e" || h === "w", vert = h === "n" || h === "s";
      if (horiz || (!vert && Math.abs(dx) * st.W >= Math.abs(dy) * st.H)) hh = w * k / A; else w = hh * A / k;
      // anchor: the opposite edge / corner; edges keep the other axis centred
      const cx = s.x + s.w / 2, cy = s.y + s.h / 2;
      let nx = h.includes("w") ? x1 - w : h.includes("e") ? x0 : cx - w / 2;
      let ny = h.includes("n") ? y1 - hh : h.includes("s") ? y0 : cy - hh / 2;
      // too big for the frame: shrink about the anchor
      const ax = h.includes("w") ? x1 : h.includes("e") ? x0 : cx, ay = h.includes("n") ? y1 : h.includes("s") ? y0 : cy;
      let f = 1;
      if (nx < 0) f = Math.min(f, (ax - 0) / Math.max(1e-9, ax - nx));
      if (nx + w > 1) f = Math.min(f, (1 - ax) / Math.max(1e-9, nx + w - ax));
      if (ny < 0) f = Math.min(f, (ay - 0) / Math.max(1e-9, ay - ny));
      if (ny + hh > 1) f = Math.min(f, (1 - ay) / Math.max(1e-9, ny + hh - ay));
      if (f < 1) { w *= f; hh *= f; nx = h.includes("w") ? x1 - w : h.includes("e") ? x0 : cx - w / 2; ny = h.includes("n") ? y1 - hh : h.includes("s") ? y0 : cy - hh / 2; }
      return { x: nx, y: ny, w, h: hh };
    }

    // ── controls ──
    $$("[data-ratio]").forEach(b => b.addEventListener("click", () => { setRatio(b.dataset.ratio); commit(); }));
    $$("[data-px]").forEach(el => {
      const upd = () => {
        const v = Math.max(0, Math.round(+el.value || 0)), k = el.dataset.px, px = toPx(st.rect);
        px[k] = v;
        const A = aspect();
        if (A && k === "w") px.h = Math.round(px.w / A); else if (A && k === "h") px.w = Math.round(px.h * A);
        st.rect = norm({ x: px.x / st.W, y: px.y / st.H, w: px.w / st.W, h: px.h / st.H });
        paint(); live();
      };
      el.addEventListener("input", upd);
      el.addEventListener("change", () => { upd(); el.value = toPx(st.rect)[el.dataset.px]; });
      el.addEventListener("blur", () => { el.value = toPx(st.rect)[el.dataset.px]; });
    });
    $$("[data-fit]").forEach(b => b.addEventListener("click", () => { st.fit = b.dataset.fit; paint(); live(); }));
    $$("input[name=edCdScope]").forEach(r => r.addEventListener("change", () => { if (r.checked) { st.scope = r.value; live(); } }));
    $("#edCdPhone").addEventListener("change", (e) => { st.phone = e.target.checked; live(); });
    const step = (d) => { lt = clamp(lt + d, 0, Math.max(0, it.dur - 1 / E.fps())); pv.seek(E.snapFrame(it.start + lt)); seekOwn(); paint(); };
    $("[data-cd=prev]").addEventListener("click", () => step(-1));
    $("[data-cd=next]").addEventListener("click", () => step(1));
    $("#edCdRange").addEventListener("input", (e) => { lt = 0; step(clamp(+e.target.value / 1000 * it.dur, 0, it.dur)); });
    $("[data-cd=bars]").addEventListener("click", async (e) => {
      const btn = e.currentTarget; if (st.busy) return;
      st.busy = true; btn.disabled = true; st.status = "Looking for black bars…"; paint();
      const r = await E.detectBars(id0);
      st.busy = false; btn.disabled = false;
      if (!document.body.contains(ov)) return;
      const use = (b, rect, note) => {
        if (r.srcW && r.srcH && (r.srcW !== st.W || r.srcH !== st.H)) { st.W = r.srcW; st.H = r.srcH; layout(); }
        setRatio("free"); st.rect = norm(rect);
        st.status = note + barText(b) + "."; st.partial = null;
        commit();
      };
      if (r && r.found && r.rect) use(r.bars, r.rect, "Bars found: ");
      else if (r && r.partial && r.partial.rect) {
        st.partial = () => use(r.partial.bars, r.partial.rect, "Cropped the bars of part of the clip: ");
        st.status = `Bars in only part of this clip (${r.partial.samples} of ${r.samples} frames): ${barText(r.partial.bars)}. Split the clip where they start, or use them for all of it.`;
        paint();
      } else {
        st.status = r && r.error ? "Could not check: " + r.error : "No black bars in this clip.";
        st.partial = null; paint();
      }
    });
    $("[data-cd=partial]").addEventListener("click", () => st.partial && st.partial());
    function barText(b) {
      b = b || {}; const parts = [];
      if (b.top || b.bottom) parts.push(b.top === b.bottom ? `${b.top} px top and bottom` : `${b.top} px top, ${b.bottom} px bottom`);
      if (b.left || b.right) parts.push(b.left === b.right ? `${b.left} px left and right` : `${b.left} px left, ${b.right} px right`);
      return parts.join(", ");
    }
    ov.addEventListener("keydown", (e) => {
      if (e.target.matches("input[type=number]") && (e.key === "ArrowUp" || e.key === "ArrowDown")) { setTimeout(() => e.target.dispatchEvent(new Event("input")), 0); }
    });

    window.addEventListener("resize", layout);
    if (E.kind(it) === "image") ensureOwn();
    requestAnimationFrame(() => { layout(); live(); draw(); });
    ov._crop = st;   // tests read the state
    return ov;
  };
})();
