// Live hover previews — ONE shared player for the gallery cards and the editor bin's clip cards.
// Hover a card (or focus it with the keyboard): after a short delay a muted, looping preview plays over the thumbnail;
// moving the mouse across the picture scrubs it, a thin line at the bottom shows where you are; leaving fades back to
// the still. One <video> element serves every card and lets go of its file on leave. The previews are small H.264
// copies built by C# (Services/Capture/HoverPreview.cs) and served from https://cliphover.local/.
(function () {
  "use strict";
  const SC = window.SC; if (!SC) return;
  const bridge = () => (window.chrome && window.chrome.webview && window.chrome.webview.hostObjects) ? window.chrome.webview.hostObjects.clipsBridge : null;
  // Await the host-object call (like app.js's clipsNative): touching `.catch` on its result goes through the bridge
  // proxy as a remote member call and failed inside it ("e is not a function").
  const call = async (fn) => { const b = bridge(); if (!b) return null; try { return await fn(b); } catch { return null; } };

  const DELAY = 140;           // ms of hover before the preview starts (a pass across the grid starts nothing)
  const SCRUB_PX = 6;          // horizontal movement that switches from "play" to "scrub"
  const RESUME_MS = 650;       // after scrubbing, playback goes on from there once the mouse rests
  const urls = new Map();      // clip name → preview URL (built)
  const st = new Map();        // clip name → "building" | "blocked" | "fail" | "off"
  const lastT = new Map();     // clip name → where the user left the preview (s)
  const asked = new Set();     // requests in flight
  const roots = [];            // { root, o, io, vis:Set }
  let cur = null, raf = 0, releaseT = 0, video = null, bar = null, fill = null, visT = 0, visSig = "";
  const stats = { starts: 0, lastMs: 0, lastFromEnterMs: 0, seeks: 0 };

  const enabled = () => !(SC.state && SC.state.settings && SC.state.settings.hoverPreviews === false);

  function els() {
    if (video) return;
    video = document.createElement("video");
    video.className = "hp-video";
    video.muted = true; video.defaultMuted = true; video.loop = true; video.playsInline = true; video.preload = "auto";
    video.disablePictureInPicture = true; video.tabIndex = -1; video.setAttribute("aria-hidden", "true");
    video.addEventListener("playing", () => shown());
    video.addEventListener("seeked", () => { if (cur && cur.mounted && cur.scrub) shown(); });
    video.addEventListener("error", () => {
      if (!cur || !cur.mounted) return;
      const n = cur.name; urls.delete(n); st.delete(n); cur.mounted = false; unmount(true);
      request(n, true);   // the file changed under us (re-keyed): ask again
    });
    bar = document.createElement("div"); bar.className = "hp-bar"; bar.setAttribute("aria-hidden", "true");
    fill = document.createElement("div"); fill.className = "hp-fill"; bar.appendChild(fill);
  }

  function request(name, force) {
    if (!force && (urls.has(name) || asked.has(name) || st.get(name) === "fail")) return;
    asked.add(name);
    call(b => b.HoverPreviewRequest(String(name)));
  }

  // C#: the preview's state for a clip (also pushed when a background build finishes).
  window.onHoverPreview = (name, url, state) => {
    try {
      asked.delete(name);
      if (state === "ready" && url) { urls.set(name, url); st.delete(name); }
      else st.set(name, state);
      if (!cur || cur.name !== name || !cur.begun) return;
      if (state === "ready" && url && !cur.mounted) mount(url);
      else if (state === "building") cur.thumb.classList.add("hp-loading");
      else if (state !== "ready") cur.thumb.classList.remove("hp-loading");
    } catch {}
  };

  function enter(card, r, via, x) {
    if (cur && cur.card === card) return;
    leave();
    if (!enabled() || (r.o.blocked && r.o.blocked())) return;
    const name = r.o.name(card); if (!name) return;
    const thumb = card.querySelector(r.o.thumb); if (!thumb) return;
    cur = { card, thumb, name, r, via, t0: performance.now(), x0: x == null ? null : x, begun: false, mounted: false, scrub: false, frac: -1, resumeT: 0, shownAt: 0 };
    request(name);
    cur.timer = setTimeout(begin, DELAY);
  }

  function begin() {
    if (!cur) return;
    cur.begun = true; cur.tBegin = performance.now();
    const url = urls.get(cur.name);
    if (url) mount(url);
    else if (st.get(cur.name) === "building" || asked.has(cur.name)) cur.thumb.classList.add("hp-loading");
  }

  function mount(url) {
    els();
    clearTimeout(releaseT);
    const c = cur;
    c.mounted = true;
    c.thumb.classList.add("hp-host");
    if (video.parentNode !== c.thumb) c.thumb.appendChild(video);
    if (bar.parentNode !== c.thumb) c.thumb.appendChild(bar);
    const t = lastT.get(c.name) || 0;
    if (video.getAttribute("src") !== url) { video.src = url; }
    const go = () => {
      if (cur !== c) return;
      const d = video.duration || 0;
      if (c.frac >= 0 && d) video.currentTime = c.frac * d;
      else if (t > 0 && d && t < d - 0.5) video.currentTime = t;
      else if (video.currentTime > 0 && !t) video.currentTime = 0;
      if (!c.scrub) { const p = video.play(); if (p && p.catch) p.catch(() => {}); }
      if (!video.paused && video.readyState >= 2) shown();   // still playing from a moment ago: no new "playing" event
    };
    if (video.readyState >= 1) go(); else video.addEventListener("loadedmetadata", go, { once: true });
    tick();
  }

  // First frame on screen: fade the preview in over the still.
  function shown() {
    if (!cur || !cur.mounted || cur.shownAt) return;
    const c = cur;
    const reveal = () => {
      if (cur !== c || c.shownAt) return;
      c.shownAt = performance.now();
      stats.starts++; stats.lastMs = Math.round(c.shownAt - (c.tBegin || c.t0)); stats.lastFromEnterMs = Math.round(c.shownAt - c.t0);
      c.thumb.classList.remove("hp-loading");
      c.thumb.classList.add("hp-on");
    };
    if (video.requestVideoFrameCallback) video.requestVideoFrameCallback(() => reveal()); else reveal();
    setTimeout(reveal, 120);   // a paused (scrubbed) video presents no new frames: show it anyway
  }

  function unmount(now) {
    if (!video) return;
    const v = video;
    const done = () => {
      if (cur && cur.mounted) return;   // already playing on another card
      try { v.pause(); } catch {}
      v.removeAttribute("src"); try { v.load(); } catch {}   // let go of the file + decoder
      v.remove(); bar.remove();
    };
    clearTimeout(releaseT);
    if (now) done(); else releaseT = setTimeout(done, 180);   // after the fade-out
  }

  function leave() {
    const c = cur; if (!c) return;
    cur = null;
    clearTimeout(c.timer); clearTimeout(c.resumeT);
    c.thumb.classList.remove("hp-loading", "hp-on");
    if (c.mounted && video) {
      const d = video.duration || 0, t = video.currentTime || 0;
      if (d && t > 0.3 && t < d - 0.5) lastT.set(c.name, t); else lastT.delete(c.name);
      setTimeout(() => { if (!cur || cur.thumb !== c.thumb) c.thumb.classList.remove("hp-host"); }, 180);
      unmount(false);
    } else c.thumb.classList.remove("hp-host");
    cancelAnimationFrame(raf); raf = 0;
  }

  // One rAF loop while a preview is up: the progress line, scrub seeks, and the card being rebuilt under us.
  function tick() {
    cancelAnimationFrame(raf);
    raf = requestAnimationFrame(function loop() {
      raf = 0;
      const c = cur; if (!c || !c.mounted) return;
      if ((c.r.o.blocked && c.r.o.blocked()) || !enabled()) { leave(); return; }
      if (!c.card.isConnected && !rebind(c)) { leave(); return; }
      const d = video.duration || 0;
      if (c.scrub && c.frac >= 0 && d && !video.seeking) {
        const want = c.frac * d;
        if (Math.abs(want - video.currentTime) > 1 / 60) { video.currentTime = want; stats.seeks++; }
      }
      const f = c.scrub && c.frac >= 0 ? c.frac : (d ? video.currentTime / d : 0);
      fill.style.transform = "scaleX(" + Math.max(0, Math.min(1, f)).toFixed(4) + ")";
      raf = requestAnimationFrame(loop);
    });
  }

  // The gallery / bin re-rendered (innerHTML) while hovering: carry the preview to the new card of the same clip.
  function rebind(c) {
    const sel = c.r.o.card + '[data-name="' + ((window.CSS && CSS.escape) ? CSS.escape(c.name) : c.name.replace(/["\\]/g, "\\$&")) + '"]';
    const card = c.r.root.querySelector(sel);
    if (!card || !card.matches(":hover")) return false;
    const thumb = card.querySelector(c.r.o.thumb); if (!thumb) return false;
    c.card = card; c.thumb = thumb;
    thumb.classList.add("hp-host", "hp-on");
    thumb.appendChild(video); thumb.appendChild(bar);
    if (!c.scrub) { const p = video.play(); if (p && p.catch) p.catch(() => {}); }
    return true;
  }

  function onMove(e) {
    const c = cur; if (!c || e.pointerType === "touch") return;
    const r = c.thumb.getBoundingClientRect();
    const inThumb = e.clientY >= r.top && e.clientY <= r.bottom && e.clientX >= r.left && e.clientX <= r.right;
    if (c.x0 == null) c.x0 = e.clientX;
    if (!inThumb) return;
    if (!c.scrub && Math.abs(e.clientX - c.x0) < SCRUB_PX) return;
    if (!c.scrub) { c.scrub = true; }
    c.frac = Math.max(0, Math.min(1, (e.clientX - r.left) / Math.max(1, r.width)));
    if (c.mounted && video && !video.paused) video.pause();
    clearTimeout(c.resumeT);
    c.resumeT = setTimeout(() => {
      if (cur !== c || !c.mounted) return;
      c.scrub = false; c.frac = -1; c.x0 = null;   // next movement starts a fresh scrub
      const p = video.play(); if (p && p.catch) p.catch(() => {});
    }, RESUME_MS);
    if (c.mounted && !raf) tick();
  }

  // ── visible cards → the warm queue (C# builds what is on screen first) ──
  function visChanged() {
    clearTimeout(visT);
    visT = setTimeout(() => {
      const names = [];
      for (const r of roots) for (const el of r.root.querySelectorAll(r.o.card)) if (r.vis.has(el)) { const n = r.o.name(el); if (n && !names.includes(n)) names.push(n); }
      const sig = names.join("|"); if (sig === visSig || !enabled()) return; visSig = sig;
      call(b => b.HoverPreviewVisible(JSON.stringify(names.slice(0, 60))));
    }, 350);
  }
  function scan(root) {
    for (const r of roots) {
      if (root && r.root !== root) continue;
      r.io.disconnect(); r.vis.clear();
      r.root.querySelectorAll(r.o.card).forEach(el => { if (!(r.o.skip && r.o.skip(el))) r.io.observe(el); });
      if (cur && cur.r === r && !cur.card.isConnected && cur.mounted) rebind(cur) || leave();
    }
  }

  /** Wire a container whose cards get previews. o = { card, thumb, name(el), skip(el)?, blocked()?, scroller?, leaveOnClick? } */
  function attach(root, o) {
    if (!root || roots.some(r => r.root === root)) return;
    const r = { root, o, vis: new Set() };
    r.io = new IntersectionObserver(es => { for (const e of es) { if (e.isIntersecting) r.vis.add(e.target); else r.vis.delete(e.target); } visChanged(); }, { root: o.scroller || null, rootMargin: "120px 0px" });
    roots.push(r);
    const cardOf = (t) => { const c = t && t.closest ? t.closest(o.card) : null; return c && root.contains(c) && !(o.skip && o.skip(c)) ? c : null; };
    root.addEventListener("pointerover", e => { if (e.pointerType === "touch") return; const c = cardOf(e.target); if (c) enter(c, r, "pointer", e.clientX); });
    root.addEventListener("pointerout", e => {
      if (!cur || cur.r !== r) return;
      const to = e.relatedTarget;
      if (to && cur.card.contains(to)) return;
      if (cardOf(e.target) === cur.card || !cur.card.isConnected) leave();
    });
    root.addEventListener("pointermove", onMove, { passive: true });
    root.addEventListener("dragstart", () => leave(), true);   // the drag ghost is the plain card; the bin's drop still works
    if (o.leaveOnClick) root.addEventListener("click", () => leave(), true);
    root.addEventListener("focusin", e => { const c = cardOf(e.target); if (c && e.target === c && (!cur || cur.via !== "pointer")) enter(c, r, "focus", null); });
    root.addEventListener("focusout", e => { if (cur && cur.r === r && cur.via === "focus" && e.target === cur.card) leave(); });
    scan(root);
  }

  window.SCHover = {
    attach, scan, leave, stats,
    /** Settings switch: off stops the preview at once and the warmer in C#. */
    setEnabled(on) { if (!on) leave(); visSig = ""; call(b => b.SetHoverPreviews(!!on)); if (on) visChanged(); },
    get video() { return video; }, get current() { return cur ? cur.name : ""; }, url: (n) => urls.get(n) || "",
  };
  // tell C# the saved switch (it also reads config.json at start)
  call(b => b.SetHoverPreviews(enabled()));

  // The gallery (#galleryHost scrolls; cards are rebuilt by renderGallery, which calls scan()). The editor bin attaches
  // itself in web/editor.js.
  const gh = document.getElementById("galleryHost");
  if (gh) attach(gh, {
    card: ".gal-card", thumb: ".gal-thumb", name: el => el.dataset.name || "", scroller: gh, leaveOnClick: true,
    skip: el => el.classList.contains("gal-saving") || !el.dataset.name,
    blocked: () => SC.view !== "gallery" || !!document.querySelector("#clipPage:not([hidden])"),
  });
})();
