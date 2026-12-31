"use strict";

/* ----------------------------------------------------------------- bridge */
const bridge = (() => {
  const wv = window.chrome && window.chrome.webview;
  const pending = new Map();
  const listeners = {};
  let seq = 0;
  const api = {
    call(cmd, args = {}, onProgress) {
      const id = ++seq;
      return new Promise((resolve, reject) => {
        pending.set(id, { resolve, reject, onProgress });
        if (wv) wv.postMessage({ id, cmd, args });
        else window.__mock(cmd, args).then(r => api._recv({ type: "reply", id, ok: true, result: r }), e => api._recv({ type: "reply", id, ok: false, error: String(e) }));
      });
    },
    on(name, fn) { (listeners[name] = listeners[name] || []).push(fn); },
    _recv(msg) {
      if (msg.type === "reply") {
        const p = pending.get(msg.id); if (!p) return;
        pending.delete(msg.id);
        msg.ok ? p.resolve(msg.result) : p.reject(new Error(msg.error || "Something went wrong"));
      } else if (msg.type === "event") {
        if (msg.name === "progress") { const p = pending.get(msg.data.req); if (p && p.onProgress) p.onProgress(msg.data.pct); return; }
        (listeners[msg.name] || []).forEach(fn => fn(msg.data));
      }
    },
  };
  if (wv) wv.addEventListener("message", e => api._recv(e.data));
  return api;
})();

/* ----------------------------------------------------------------- helpers */
const $ = s => document.querySelector(s);
const $$ = s => Array.from(document.querySelectorAll(s));
function el(tag, attrs = {}, ...kids) {
  const n = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs)) {
    if (v == null || v === false) continue;
    if (k === "class") n.className = v;
    else if (k === "text") n.textContent = v;
    else if (k.startsWith("on")) n.addEventListener(k.slice(2), v);
    else n.setAttribute(k, v === true ? "" : v);
  }
  for (const k of kids.flat()) if (k != null) n.append(k.nodeType ? k : document.createTextNode(k));
  return n;
}
const svgStar = () => { const s = document.createElementNS("http://www.w3.org/2000/svg", "svg"); s.setAttribute("viewBox", "0 0 20 20"); s.innerHTML = '<path d="M10 2.8l2.2 4.6 5 .7-3.6 3.5.9 5-4.5-2.4-4.5 2.4.9-5L2.8 8.1l5-.7z"/>'; return s; };

function fmtDur(s) { s = Math.max(0, Math.round(s || 0)); const m = Math.floor(s / 60); return `${m}:${String(s % 60).padStart(2, "0")}`; }
function fmtTc(s) { s = Math.max(0, s || 0); const m = Math.floor(s / 60); const r = s - m * 60; return `${m}:${r.toFixed(2).padStart(5, "0")}`; }
function fmtSize(b) { if (b >= 1e9) return (b / 1e9).toFixed(1) + " GB"; if (b >= 1e6) return Math.round(b / 1e6) + " MB"; return Math.max(1, Math.round(b / 1e3)) + " KB"; }
function dayKey(ms) { const d = new Date(ms); return new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime(); }
function dayLabel(key) {
  const today = dayKey(Date.now()), diff = Math.round((today - key) / 864e5);
  if (diff === 0) return "Today"; if (diff === 1) return "Yesterday";
  const d = new Date(key);
  if (diff < 7) return d.toLocaleDateString(undefined, { weekday: "long" });
  return d.toLocaleDateString(undefined, { month: "long", day: "numeric", year: d.getFullYear() === new Date().getFullYear() ? undefined : "numeric" });
}
function timeOfDay(ms) { return new Date(ms).toLocaleTimeString(undefined, { hour: "numeric", minute: "2-digit" }); }
function resLabel(c) { return c.height ? `${c.height}p${c.fps ? Math.round(c.fps) : ""}` : ""; }

/* ----------------------------------------------------------------- state */
const state = {
  clips: [], totalBytes: 0, view: "all", game: null, search: "", sort: "new",
  current: null, settings: null, status: null, init: null,
};

/* ----------------------------------------------------------------- jobs (toasts) */
function job(title) {
  const pct = el("span", { text: "" });
  const bar = el("i");
  const node = el("div", { class: "job" }, el("div", { class: "job-title" }, el("span", { text: title }), pct), el("div", { class: "job-bar" }, bar));
  $("#jobs").append(node);
  const api = {
    progress(p) { pct.textContent = Math.round(p) + "%"; bar.style.width = p + "%"; },
    done(text, action) {
      node.classList.add("done"); node.firstChild.firstChild.textContent = text; pct.textContent = "";
      if (action) node.append(el("button", { class: "job-link", text: action.label, onclick: () => { action.run(); node.remove(); } }));
      setTimeout(() => node.remove(), action ? 6000 : 2600);
    },
    fail(err) { node.classList.add("error", "done"); node.firstChild.firstChild.textContent = String(err.message || err); pct.textContent = ""; setTimeout(() => node.remove(), 7000); },
  };
  return api;
}
const toast = text => job(text).done(text);

/* ----------------------------------------------------------------- modal */
function modal({ title, text, input, ok = "OK", danger = false, options }) {
  return new Promise(resolve => {
    const m = $("#modal"), inp = $("#modal-input"), okb = $("#modal-ok");
    $("#modal-title").textContent = title; $("#modal-text").textContent = text || "";
    $("#modal-text").hidden = !text;
    inp.hidden = input == null; inp.value = input || "";
    const dl = $("#game-list"); dl.replaceChildren(...(options || []).map(o => el("option", { value: o })));
    okb.textContent = ok; okb.className = "btn " + (danger ? "btn-danger" : "btn-accent");
    m.hidden = false;
    (input != null ? inp : okb).focus(); if (input != null) inp.select();
    const close = v => { m.hidden = true; okb.onclick = cancel.onclick = inp.onkeydown = m.onclick = null; resolve(v); };
    const cancel = $("#modal-cancel");
    okb.onclick = () => close(input != null ? inp.value : true);
    cancel.onclick = () => close(null);
    m.onclick = e => { if (e.target === m) close(null); };
    inp.onkeydown = e => { if (e.key === "Enter") okb.click(); if (e.key === "Escape") close(null); };
  });
}

/* ----------------------------------------------------------------- navigation */
function show(view, game) {
  if (state.view === "player" && view !== "player") leavePlayer();
  state.view = view;
  if (view !== "player") state.game = game || null;
  $("#view-library").hidden = !(view === "all" || view === "fav" || view === "game");
  $("#view-player").hidden = view !== "player";
  $("#view-settings").hidden = view !== "settings";
  $$(".nav-item").forEach(b => b.classList.toggle("active",
    (b.dataset.view === view && !b.dataset.game) || (view === "game" && b.dataset.game === game)));
  if (view === "settings") fillSettings();
  if (!$("#view-library").hidden) renderGrid();
}

/* ----------------------------------------------------------------- library */
async function loadClips() {
  const r = await bridge.call("list");
  state.clips = r.clips; state.totalBytes = r.totalBytes;
  renderNav(); if (!$("#view-library").hidden) renderGrid();
}

function renderNav() {
  const games = new Map();
  for (const c of state.clips) games.set(c.game, (games.get(c.game) || 0) + 1);
  $("#count-all").textContent = state.clips.length || "";
  const favs = state.clips.filter(c => c.fav).length;
  $("#count-fav").textContent = favs || "";
  const box = $("#games");
  box.replaceChildren(...[...games.entries()].sort((a, b) => a[0].localeCompare(b[0])).map(([g, n]) =>
    el("button", { class: "nav-item" + (state.view === "game" && state.game === g ? " active" : ""), "data-view": "game", "data-game": g, title: g, onclick: () => show("game", g) },
      el("span", { class: "game-initial", text: g.trim().charAt(0).toUpperCase() }), el("span", { class: "label", text: g }), el("span", { class: "count", text: n }))));
  if (!games.size) box.append(el("div", { class: "nav-item", style: "cursor:default", text: "Clips get sorted by game" }));
}

function visibleClips() {
  let list = state.clips;
  if (state.view === "fav") list = list.filter(c => c.fav);
  if (state.view === "game") list = list.filter(c => c.game === state.game);
  const q = state.search.trim().toLowerCase();
  if (q) list = list.filter(c => c.name.toLowerCase().includes(q) || c.game.toLowerCase().includes(q));
  const by = {
    new: (a, b) => b.created - a.created, old: (a, b) => a.created - b.created,
    long: (a, b) => b.duration - a.duration, big: (a, b) => b.size - a.size,
    name: (a, b) => a.name.localeCompare(b.name, undefined, { numeric: true }),
  }[state.sort];
  return list.slice().sort(by);
}

function renderGrid() {
  const list = visibleClips();
  const title = state.view === "fav" ? "Favorites" : state.view === "game" ? state.game : "All clips";
  $("#lib-title").textContent = title;
  const bytes = list.reduce((s, c) => s + c.size, 0);
  $("#lib-meta").textContent = list.length ? `${list.length} clip${list.length === 1 ? "" : "s"}, ${fmtSize(bytes)}` : "";
  const grid = $("#grid");
  const st = state.status || {};
  $("#empty-key").textContent = st.hotkey || "Alt+F10";
  $("#empty").hidden = list.length > 0;
  if (!list.length) {
    $(".empty-title").textContent = state.search ? "No clips match" : state.view === "fav" ? "No favorites yet" : "No clips yet";
    $("#empty-text").textContent = state.search ? "Try a different search." :
      state.view === "fav" ? "Open a clip and press the star, or press F while it's playing." :
      `Play something, then press ${st.hotkey || "the hotkey"} to save the last ${st.clipSeconds || 60} seconds. Clips show up here right away.`;
  }
  const groups = [];
  if (state.sort === "new" || state.sort === "old") {
    const m = new Map();
    for (const c of list) { const k = dayKey(c.created); if (!m.has(k)) m.set(k, []); m.get(k).push(c); }
    for (const [k, v] of m) groups.push({ label: dayLabel(k), clips: v });
  } else if (list.length) groups.push({ label: null, clips: list });
  grid.replaceChildren(...groups.map(g => el("section", { class: "day" },
    g.label ? el("h2", {}, g.label, el("span", { text: `${g.clips.length}` })) : null,
    el("div", { class: "cards" }, g.clips.map(card)))));
}

function card(c) {
  const img = c.thumb ? el("img", { src: (window.__thumbBase || "https://thumbs.liteclip/") + c.thumb, alt: "", loading: "lazy", draggable: "false", onload: e => e.target.classList.add("loaded") }) : null;
  const thumb = el("div", { class: "thumb" }, img,
    c.duration ? el("span", { class: "dur", text: fmtDur(c.duration) }) : null,
    c.fav ? el("span", { class: "star" }, svgStar()) : null);
  const subs = [state.view === "game" ? null : c.game, timeOfDay(c.created), resLabel(c)].filter(Boolean);
  const node = el("div", { class: "card", tabindex: "0", "data-id": c.id },
    thumb,
    el("div", { class: "card-body" }, el("div", { class: "card-name", text: c.name, title: c.name }), el("div", { class: "card-sub" }, subs.map(s => el("span", { text: s })))));
  node.addEventListener("click", () => openClip(c.id));
  node.addEventListener("keydown", e => { if (e.key === "Enter") openClip(c.id); });
  // Hover preview: only decodes while the pointer rests on a card.
  let t, v;
  node.addEventListener("mouseenter", () => {
    t = setTimeout(() => {
      v = el("video", { src: c.url, muted: true, autoplay: true, loop: true, playsinline: true });
      v.muted = true;
      v.addEventListener("loadedmetadata", () => { v.currentTime = Math.min(c.duration / 3 || 0, 8); });
      thumb.insertBefore(v, thumb.children[1] || null);
    }, 450);
  });
  node.addEventListener("mouseleave", () => { clearTimeout(t); if (v) { v.pause(); v.removeAttribute("src"); v.load(); v.remove(); v = null; } });
  startDragOnMove(node, () => c.id);
  return node;
}

/** Native drag-out (to Discord, Explorer...). Started by the host once the pointer moves. */
function startDragOnMove(node, getId) {
  node.addEventListener("pointerdown", e => {
    if (e.button !== 0) return;
    const x = e.clientX, y = e.clientY;
    const move = ev => {
      if (Math.hypot(ev.clientX - x, ev.clientY - y) > 8) { cleanup(); node.dataset.dragged = "1"; bridge.call("drag", { id: getId() }).catch(() => {}); setTimeout(() => delete node.dataset.dragged, 300); }
    };
    const cleanup = () => { window.removeEventListener("pointermove", move); window.removeEventListener("pointerup", cleanup); };
    window.addEventListener("pointermove", move); window.addEventListener("pointerup", cleanup);
  });
  node.addEventListener("click", e => { if (node.dataset.dragged) { e.stopImmediatePropagation(); e.preventDefault(); } }, true);
}

function upsertClip(c) {
  const i = state.clips.findIndex(x => x.id === c.id);
  if (i >= 0) state.clips[i] = c; else state.clips.push(c);
}

/* ----------------------------------------------------------------- player */
const video = $("#video"), mic = $("#mic-audio");
const P = { dur: 0, fps: 60, tin: 0, tout: 0, micReady: false };

async function openClip(id) {
  const c = state.clips.find(x => x.id === id) || await bridge.call("get", { id });
  if (!c) return;
  state.current = c;
  show("player");
  $("#clip-name").value = c.name;
  renderPlayerMeta();
  $("#btn-fav").classList.toggle("on", !!c.fav);
  P.fps = c.fps || 60; P.dur = c.duration || 0; P.tin = 0; P.tout = P.dur;
  video.src = c.url; video.playbackRate = +$("#rate").value;
  video.volume = +$("#vol").value;
  $("#mix-group").hidden = !(c.tracks >= 2);
  $("#vol-game").value = 1; $("#vol-mic").value = 1; updateMixLabels();
  mic.removeAttribute("src"); P.micReady = false;
  if (c.tracks >= 2) {
    bridge.call("micTrack", { id: c.id }).then(url => { if (state.current && state.current.id === c.id) { mic.src = url; P.micReady = true; syncMic(true); } })
      .catch(e => toast("Couldn't load the mic track: " + e.message));
  }
  drawTicks(); updateStrip();
  video.play().catch(() => {});
}

function renderPlayerMeta() {
  const c = state.current;
  const bits = [c.game, new Date(c.created).toLocaleString(undefined, { dateStyle: "medium", timeStyle: "short" }), resLabel(c), fmtSize(c.size), c.tracks >= 2 ? "game + mic tracks" : null].filter(Boolean);
  $("#clip-meta").replaceChildren(...bits.map(b => el("span", { text: b })));
}

function leavePlayer() {
  video.pause(); mic.pause();
  video.removeAttribute("src"); video.load();
  mic.removeAttribute("src"); mic.load();
  state.current = null;
}

video.addEventListener("loadedmetadata", () => {
  if (isFinite(video.duration) && video.duration > 0) { const was = P.dur; P.dur = video.duration; if (!was || P.tout >= was - 0.01) P.tout = P.dur; }
  $("#tc-dur").textContent = fmtTc(P.dur); drawTicks(); updateStrip();
});
video.addEventListener("play", () => { setPlaying(true); syncMic(true); });
video.addEventListener("pause", () => { setPlaying(false); mic.pause(); });
video.addEventListener("seeked", () => syncMic(true));
video.addEventListener("ratechange", () => { mic.playbackRate = video.playbackRate; });
video.addEventListener("ended", () => setPlaying(false));
function setPlaying(on) { $(".stage-col").classList.toggle("playing", on); $("#stage").classList.toggle("playing", on); }

function syncMic(force) {
  if (!P.micReady || !mic.src) return;
  mic.volume = Math.min(1, +$("#vol-mic").value * +$("#vol").value);
  if (force || Math.abs(mic.currentTime - video.currentTime) > 0.08) mic.currentTime = video.currentTime;
  if (!video.paused && mic.paused) mic.play().catch(() => {});
  if (video.paused && !mic.paused) mic.pause();
}
setInterval(() => { if (state.current && !video.paused) syncMic(false); }, 500);

function togglePlay() { if (video.paused) { if (video.currentTime >= P.tout - 0.02) video.currentTime = P.tin; video.play().catch(() => {}); } else video.pause(); }
function step(frames) { video.pause(); video.currentTime = Math.min(P.dur, Math.max(0, video.currentTime + frames / P.fps)); }
function seekBy(s) { video.currentTime = Math.min(P.dur, Math.max(0, video.currentTime + s)); }

function applyVolumes() {
  const master = +$("#vol").value;
  video.volume = Math.min(1, master * (+$("#vol-game").value));
  mic.volume = Math.min(1, master * (+$("#vol-mic").value));
}
function updateMixLabels() { $("#vol-game-v").value = Math.round($("#vol-game").value * 100) + "%"; $("#vol-mic-v").value = Math.round($("#vol-mic").value * 100) + "%"; }

/* replay strip */
const track = $("#strip-track");
const pct = t => (P.dur ? (t / P.dur) * 100 : 0);
function drawTicks() {
  const box = $("#strip-ticks"); box.replaceChildren();
  if (!P.dur) return;
  const major = P.dur > 240 ? 60 : P.dur > 90 ? 15 : P.dur > 30 ? 5 : 2;
  const minor = major / 5;
  for (let t = 0; t <= P.dur + 1e-6; t += minor) {
    const isMajor = Math.abs(t / major - Math.round(t / major)) < 1e-6;
    box.append(el("i", { class: isMajor ? "major" : "", style: `left:${pct(t)}%` }));
    if (isMajor && t < P.dur - major * 0.4) box.append(el("b", { style: `left:${pct(t)}%`, text: fmtDur(t) }));
  }
}
function updateStrip() {
  const a = pct(P.tin), b = pct(P.tout);
  $("#sel").style.left = a + "%"; $("#sel").style.width = (b - a) + "%";
  $("#shade-l").style.width = a + "%"; $("#shade-r").style.width = (100 - b) + "%";
  $("#h-in").style.left = a + "%"; $("#h-out").style.left = b + "%";
  $("#r-in").textContent = fmtTc(P.tin); $("#r-out").textContent = fmtTc(P.tout); $("#r-len").textContent = fmtTc(P.tout - P.tin);
  const trimmed = P.tin > 0.01 || P.tout < P.dur - 0.01;
  $("#btn-trim").disabled = !trimmed; $("#btn-reset-trim").disabled = !trimmed;
}
function tick() {
  if (state.current) {
    $("#playhead").style.left = pct(video.currentTime) + "%";
    $("#tc-now").textContent = fmtTc(video.currentTime);
    if (!video.paused && (P.tin > 0.01 || P.tout < P.dur - 0.01) && video.currentTime >= P.tout) { video.pause(); video.currentTime = P.tout; }
  }
  requestAnimationFrame(tick);
}
requestAnimationFrame(tick);

function timeAt(clientX) { const r = track.getBoundingClientRect(); return Math.min(1, Math.max(0, (clientX - r.left) / r.width)) * P.dur; }
function dragOn(target, onMove) {
  target.addEventListener("pointerdown", e => {
    if (e.button !== 0) return;
    e.preventDefault(); e.stopPropagation();
    target.setPointerCapture(e.pointerId);
    onMove(e);
    const mv = ev => onMove(ev);
    const up = () => { target.removeEventListener("pointermove", mv); target.removeEventListener("pointerup", up); };
    target.addEventListener("pointermove", mv); target.addEventListener("pointerup", up);
  });
}
dragOn(track, e => { video.currentTime = timeAt(e.clientX); });
const minLen = () => Math.max(0.2, 2 / P.fps);
dragOn($("#h-in"), e => { P.tin = Math.min(timeAt(e.clientX), P.tout - minLen()); video.currentTime = P.tin; updateStrip(); });
dragOn($("#h-out"), e => { P.tout = Math.max(timeAt(e.clientX), P.tin + minLen()); video.currentTime = P.tout; updateStrip(); });
for (const [id, which] of [["#h-in", "tin"], ["#h-out", "tout"]]) {
  $(id).addEventListener("keydown", e => {
    const d = (e.shiftKey ? 1 : 1 / P.fps) * (e.key === "ArrowLeft" ? -1 : e.key === "ArrowRight" ? 1 : 0);
    if (!d) return; e.preventDefault(); e.stopPropagation();
    if (which === "tin") P.tin = Math.max(0, Math.min(P.tin + d, P.tout - minLen())); else P.tout = Math.min(P.dur, Math.max(P.tout + d, P.tin + minLen()));
    video.currentTime = P[which]; updateStrip();
  });
}
function setIn() { P.tin = Math.min(video.currentTime, P.tout - minLen()); updateStrip(); }
function setOut() { P.tout = Math.max(video.currentTime, P.tin + minLen()); updateStrip(); }

/* player actions */
async function runJob(title, cmd, args, doneText) {
  const j = job(title);
  try {
    const c = await bridge.call(cmd, args, p => j.progress(p));
    upsertClip(c); renderNav();
    j.done(doneText, { label: "Open it", run: () => openClip(c.id) });
    return c;
  } catch (e) { j.fail(e); }
}

$("#btn-trim").onclick = () => runJob("Saving trimmed copy", "trim", { id: state.current.id, start: P.tin, end: P.tout, precise: $("#precise").checked }, "Trimmed copy saved");
$$("[data-mb]").forEach(b => b.onclick = () => runJob(`Shrinking to ${b.dataset.mb} MB`, "compress", { id: state.current.id, mb: +b.dataset.mb }, `Saved a ${b.dataset.mb} MB copy`));
$("#btn-mix").onclick = () => runJob("Saving with your mix", "mix", { id: state.current.id, game: +$("#vol-game").value, mic: +$("#vol-mic").value }, "Mixed copy saved");
$("#btn-copy").onclick = async () => { try { await bridge.call("copy", { id: state.current.id }); toast("Copied. Paste it into Discord or a folder."); } catch (e) { toast(e.message); } };
$("#btn-reveal").onclick = () => bridge.call("reveal", { id: state.current.id });
startDragOnMove($("#drag-out"), () => state.current.id);

async function toggleFav(c = state.current) {
  if (!c) return;
  c.fav = !c.fav;
  $("#btn-fav").classList.toggle("on", c.fav);
  await bridge.call("fav", { id: c.id, fav: c.fav }).catch(() => {});
  renderNav();
}
$("#btn-fav").onclick = () => toggleFav();

async function rename() {
  const c = state.current, name = $("#clip-name").value.trim();
  if (!c || !name || name === c.name) { $("#clip-name").value = c ? c.name : ""; return; }
  const t = video.currentTime, playing = !video.paused;
  video.pause(); video.removeAttribute("src"); video.load(); // release the file so Windows lets us rename it
  mic.removeAttribute("src"); mic.load();
  try {
    const n = await bridge.call("rename", { id: c.id, name });
    state.clips = state.clips.filter(x => x.id !== c.id); upsertClip(n);
    state.current = n; renderNav(); renderPlayerMeta();
    toast("Renamed");
  } catch (e) { toast(e.message); $("#clip-name").value = c.name; }
  const cur = state.current;
  video.src = cur.url; video.currentTime = t; if (playing) video.play().catch(() => {});
  if (cur.tracks >= 2) bridge.call("micTrack", { id: cur.id }).then(u => { mic.src = u; P.micReady = true; syncMic(true); }).catch(() => {});
}
$("#clip-name").addEventListener("keydown", e => { if (e.key === "Enter") e.target.blur(); if (e.key === "Escape") { e.target.value = state.current.name; e.target.blur(); } e.stopPropagation(); });
$("#clip-name").addEventListener("blur", rename);

$("#btn-move").onclick = async () => {
  const c = state.current;
  const games = [...new Set(state.clips.map(x => x.game))].filter(g => g !== "Unsorted");
  const g = await modal({ title: "Move to game", text: "Pick a game or type a new name. The clip moves into that game's folder.", input: c.game === "Unsorted" ? "" : c.game, ok: "Move", options: games });
  if (!g || !g.trim() || g === c.game) return;
  video.pause(); video.removeAttribute("src"); video.load(); mic.removeAttribute("src"); mic.load();
  try {
    const n = await bridge.call("move", { id: c.id, game: g.trim() });
    state.clips = state.clips.filter(x => x.id !== c.id); upsertClip(n); renderNav();
    openClip(n.id); toast("Moved to " + n.game);
  } catch (e) { toast(e.message); openClip(c.id); }
};

$("#btn-delete").onclick = async () => {
  const c = state.current;
  if (!await modal({ title: "Delete this clip?", text: `"${c.name}" goes to the Recycle Bin, so you can still get it back.`, ok: "Delete clip", danger: true })) return;
  leavePlayer();
  try {
    await bridge.call("delete", { id: c.id });
    state.clips = state.clips.filter(x => x.id !== c.id);
    renderNav(); show(state.game ? "game" : "all", state.game && state.clips.some(x => x.game === state.game) ? state.game : null);
    toast("Moved to the Recycle Bin");
  } catch (e) { toast(e.message); openClip(c.id); }
};

/* ----------------------------------------------------------------- recorder status */
function renderStatus(st) {
  state.status = st;
  const rec = $("#rec");
  rec.classList.toggle("live", !!st.recording);
  $("#rec-text").textContent = st.paused ? "Paused" : st.recording ? "Recording" : "Not recording";
  const sub = $("#rec-sub"); sub.replaceChildren();
  if (st.recording) sub.append("Press ", el("kbd", { text: st.hotkey }), ` to save the last ${st.clipSeconds} s`);
  else sub.textContent = st.paused ? "Nothing is being captured." : st.text;
  $("#btn-pause").textContent = st.paused ? "Resume" : "Pause";
  $("#enc-active").textContent = st.recording && st.encoder ? "Using " + st.encoder : "";
  $("#btn-save-now").disabled = !st.recording;
}
bridge.on("status", renderStatus);
bridge.on("clipAdded", c => { upsertClip(c); renderNav(); if (!$("#view-library").hidden) renderGrid(); });
bridge.on("thumb", ({ id, thumb }) => {
  const c = state.clips.find(x => x.id === id); if (!c) return;
  c.thumb = thumb;
  bridge.call("get", { id }).then(n => { if (n) { Object.assign(c, n); } if (!$("#view-library").hidden) refreshCard(id); }).catch(() => {});
});
let refreshTimer = null;
function refreshCard() { clearTimeout(refreshTimer); refreshTimer = setTimeout(() => { const y = $("#grid-wrap").scrollTop; renderGrid(); $("#grid-wrap").scrollTop = y; }, 150); }
bridge.on("navigate", page => page === "settings" ? show("settings") : (state.view === "settings" || state.view === "player") ? null : show("all"));

$("#btn-save-now").onclick = () => bridge.call("saveClipNow");
$("#btn-pause").onclick = () => bridge.call("togglePause").then(renderStatus);

/* ----------------------------------------------------------------- settings */
const S_FIELDS = ["ClipSeconds", "Hotkey", "OutputFolder", "OrganizeByGame", "OutputHeight", "Fps", "BitrateMbps", "Codec", "Effort", "Encoder", "MonitorIndex", "Capture", "CaptureCursor", "RecordSystemAudio", "Mic", "MicDeviceId", "StartWithWindows", "PlaySoundOnSave"];
function fillSettings() {
  const s = state.settings; if (!s) return;
  const mon = $("#s-MonitorIndex"); mon.replaceChildren(...state.init.monitors.map(m => el("option", { value: m.index, text: m.label })));
  const mics = $("#s-MicDeviceId"); mics.replaceChildren(...state.init.mics.map(m => el("option", { value: m.id, text: m.label })));
  const fps = $("#s-Fps"); if (![...fps.options].some(o => +o.value === s.Fps)) fps.append(el("option", { text: s.Fps }));
  for (const k of S_FIELDS) {
    const n = $("#s-" + k); if (!n) continue;
    if (n.type === "checkbox") n.checked = !!s[k]; else n.value = s[k];
  }
  updateBitrateLabel(); updateMicDevice();
  $("#settings-note").textContent = "";
  $("#version").textContent = "Version " + state.init.version;
}
function readSettings() {
  const o = {};
  for (const k of S_FIELDS) {
    const n = $("#s-" + k); if (!n) continue;
    o[k] = n.type === "checkbox" ? n.checked : (n.type === "number" || n.type === "range" || ["OutputHeight", "Fps", "MonitorIndex"].includes(k)) ? +n.value : n.value;
  }
  return o;
}
function updateBitrateLabel() {
  const v = +$("#s-BitrateMbps").value;
  const word = v < 15 ? "small files" : v < 30 ? "good" : v < 60 ? "great" : "near lossless";
  const mbPerMin = Math.round(v * 60 / 8);
  $("#bitrate-v").textContent = `${v} Mbps, ${word}, about ${mbPerMin} MB per minute`;
}
function updateMicDevice() { $("#s-MicDeviceId").disabled = $("#s-Mic").value === "Off"; }
$("#s-BitrateMbps").addEventListener("input", updateBitrateLabel);
$("#s-Mic").addEventListener("change", updateMicDevice);
$("#settings-form").addEventListener("input", () => { $("#settings-note").textContent = "Unsaved changes"; });
$("#btn-browse").onclick = async () => { const p = await bridge.call("pickFolder", { path: $("#s-OutputFolder").value }); if (p) { $("#s-OutputFolder").value = p; $("#settings-note").textContent = "Unsaved changes"; } };
$("#btn-log").onclick = () => bridge.call("openLog");

const hk = $("#s-Hotkey");
hk.addEventListener("focus", () => { hk.classList.add("listening"); hk.dataset.prev = hk.value; hk.value = "Press keys"; });
hk.addEventListener("blur", () => { hk.classList.remove("listening"); if (hk.value === "Press keys") hk.value = hk.dataset.prev; });
hk.addEventListener("keydown", e => {
  e.preventDefault(); e.stopPropagation();
  if (e.key === "Escape") { hk.value = hk.dataset.prev; hk.blur(); return; }
  if (["Control", "Shift", "Alt", "Meta"].includes(e.key)) return;
  const map = { " ": "Space", ArrowUp: "Up", ArrowDown: "Down", ArrowLeft: "Left", ArrowRight: "Right", PrintScreen: "PrintScreen", Insert: "Insert", Delete: "Delete", Home: "Home", End: "End", PageUp: "PageUp", PageDown: "Next", Pause: "Pause", ScrollLock: "Scroll" };
  let key = map[e.key] || (e.code.startsWith("Key") ? e.code.slice(3) : e.code.startsWith("Digit") ? e.code.slice(5) : e.code.startsWith("Numpad") ? "NumPad" + e.code.slice(6) : e.key.length === 1 ? e.key.toUpperCase() : e.key);
  const parts = [e.ctrlKey && "Ctrl", e.altKey && "Alt", e.shiftKey && "Shift", e.metaKey && "Win", key].filter(Boolean);
  hk.value = parts.join("+"); hk.dataset.prev = hk.value; $("#settings-note").textContent = "Unsaved changes"; hk.blur();
});

$("#settings-form").addEventListener("submit", async e => {
  e.preventDefault();
  const btn = $("#btn-save-settings"); btn.disabled = true;
  try {
    const init = await bridge.call("saveSettings", readSettings());
    state.init = init; state.settings = init.settings; renderStatus(init.status); fillSettings();
    $("#settings-note").textContent = "Saved. Recording restarted with the new settings.";
    loadClips();
  } catch (err) { $("#settings-note").textContent = err.message; }
  btn.disabled = false;
});

/* ----------------------------------------------------------------- Medal import */
const imp = { path: null, count: 0 };
async function scanMedal(path) {
  $("#imp-summary").textContent = "Looking for your Medal clips...";
  $("#imp-go").disabled = true;
  try {
    const r = await bridge.call("medalScan", { path });
    imp.path = r.path; imp.count = r.count;
    $("#imp-path").textContent = r.path || "Medal's folder wasn't found. Choose it.";
    $("#imp-path").title = r.path || "";
    if (!r.path) $("#imp-summary").textContent = "Medal's clip folder wasn't found automatically. Choose the folder Medal saves to.";
    else if (!r.count) $("#imp-summary").textContent = "No clips found in this folder. If Medal saves somewhere else, choose that folder.";
    else {
      const g = r.games.length;
      $("#imp-summary").textContent = `Found ${r.count} clip${r.count === 1 ? "" : "s"} (${fmtSize(r.bytes)}) from ${g} game${g === 1 ? "" : "s"}${g && g <= 4 ? ": " + r.games.join(", ") : ""}.`;
      $("#imp-go").disabled = false;
    }
  } catch (e) { $("#imp-summary").textContent = e.message; }
}
function closeImport() { $("#import").hidden = true; }
$("#btn-import").onclick = () => { $("#import").hidden = false; scanMedal(null); };
$("#imp-cancel").onclick = closeImport;
$("#import").addEventListener("click", e => { if (e.target.id === "import") closeImport(); });
$("#imp-change").onclick = async () => { const p = await bridge.call("pickFolder", { path: imp.path }); if (p) scanMedal(p); };
$("#imp-go").onclick = async () => {
  const move = document.querySelector("input[name=imp-mode]:checked").value === "move";
  closeImport();
  const j = job(`${move ? "Moving" : "Copying"} ${imp.count} Medal clips`);
  try {
    const r = await bridge.call("medalImport", { path: imp.path, move }, p => j.progress(p));
    const parts = [`Imported ${r.imported} clip${r.imported === 1 ? "" : "s"}`];
    if (r.skipped) parts.push(`${r.skipped} already in your library`);
    if (r.failed) parts.push(`${r.failed} couldn't be imported (see log)`);
    j.done(parts.join(", "));
    loadClips();
  } catch (e) { j.fail(e); }
};

/* ----------------------------------------------------------------- updates */
async function checkUpdate(manual) {
  const note = $("#update-note"), btn = $("#btn-check-update");
  if (manual) { note.textContent = "Checking..."; btn.disabled = true; }
  try {
    const u = await bridge.call("checkUpdate");
    state.update = u;
    $("#btn-update").hidden = !u;
    if (u) $("#update-label").textContent = `Update to ${u.version}`;
    note.textContent = u ? `Version ${u.version} is ready.` : manual ? "You have the newest version." : "";
    if (u && manual) installUpdate();
  } catch (e) { if (manual) note.textContent = e.message; }
  btn.disabled = false;
}
async function installUpdate() {
  const u = state.update; if (!u || state.updating) return;
  const ok = await modal({ title: `Update to version ${u.version}?`, text: `Downloads ${fmtSize(u.bytes)}, then LiteClip restarts by itself. Save any moment you want to keep first, because the replay buffer starts over.`, ok: "Update now" });
  if (!ok) return;
  state.updating = true; $("#btn-update").disabled = true;
  const j = job(`Updating to ${u.version}`);
  try { await bridge.call("installUpdate", {}, p => j.progress(p)); j.done("Restarting LiteClip"); }
  catch (e) { j.fail(e); state.updating = false; $("#btn-update").disabled = false; }
}
$("#btn-update").onclick = installUpdate;
$("#btn-check-update").onclick = () => checkUpdate(true);

/* ----------------------------------------------------------------- bug report */
function closeReport() { $("#report").hidden = true; }
$("#btn-report").onclick = () => { $("#rep-error").textContent = ""; $("#report").hidden = false; $("#rep-text").focus(); };
$("#rep-cancel").onclick = closeReport;
$("#rep-send").onclick = async () => {
  const btn = $("#rep-send"); btn.disabled = true; btn.textContent = "Sending..."; $("#rep-error").textContent = "";
  try {
    await bridge.call("sendReport", { text: $("#rep-text").value, from: $("#rep-from").value, log: $("#rep-log").checked });
    $("#rep-text").value = ""; closeReport(); toast("Report sent. Thank you!");
  } catch (e) { $("#rep-error").textContent = e.message; }
  btn.disabled = false; btn.textContent = "Send report";
};

/* ----------------------------------------------------------------- wiring */
$$(".side > .nav .nav-item, .side-foot .nav-item[data-view]").forEach(b => b.onclick = () => show(b.dataset.view));
$("#search").addEventListener("input", e => { state.search = e.target.value; renderGrid(); });
$("#sort").addEventListener("change", e => { state.sort = e.target.value; renderGrid(); });
$("#btn-open-folder").onclick = () => bridge.call("openFolder");
$("#btn-back").onclick = () => show(state.game ? "game" : "all", state.game);
$("#btn-play").onclick = togglePlay; $("#big-play").onclick = togglePlay; video.addEventListener("click", togglePlay);
$("#btn-prev-frame").onclick = () => step(-1); $("#btn-next-frame").onclick = () => step(1);
$("#btn-set-in").onclick = setIn; $("#btn-set-out").onclick = setOut;
$("#btn-reset-trim").onclick = () => { P.tin = 0; P.tout = P.dur; updateStrip(); };
$("#rate").addEventListener("change", e => { video.playbackRate = +e.target.value; });
$("#vol").addEventListener("input", applyVolumes);
$("#vol-game").addEventListener("input", () => { applyVolumes(); updateMixLabels(); });
$("#vol-mic").addEventListener("input", () => { applyVolumes(); updateMixLabels(); });
document.addEventListener("contextmenu", e => { if (!e.target.matches("input[type=text], input[type=search], input:not([type]), textarea")) e.preventDefault(); });

document.addEventListener("keydown", e => {
  if (!$("#modal").hidden) { if (e.key === "Escape") $("#modal-cancel").click(); return; }
  if (!$("#import").hidden) { if (e.key === "Escape") closeImport(); return; }
  if (!$("#report").hidden) { if (e.key === "Escape") closeReport(); return; }
  const typing = e.target.matches("input[type=text], input[type=search], input[type=number], input:not([type])");
  if (state.view === "player" && !typing) {
    const k = e.key;
    if (k === " " || k === "k") { e.preventDefault(); togglePlay(); }
    else if (k === "ArrowLeft") { e.preventDefault(); seekBy(e.shiftKey ? -1 : -5); }
    else if (k === "ArrowRight") { e.preventDefault(); seekBy(e.shiftKey ? 1 : 5); }
    else if (k === ",") step(-1);
    else if (k === ".") step(1);
    else if (k === "i" || k === "I") setIn();
    else if (k === "o" || k === "O") setOut();
    else if (k === "f" || k === "F") toggleFav();
    else if (k === "Delete") $("#btn-delete").click();
    else if (k === "Escape") $("#btn-back").click();
  } else if (!typing && (e.key === "/" || (e.ctrlKey && e.key === "f")) && !$("#view-library").hidden) { e.preventDefault(); $("#search").focus(); }
});

/* ----------------------------------------------------------------- boot */
(async function boot() {
  const init = await bridge.call("ready");
  state.init = init; state.settings = init.settings;
  renderStatus(init.status);
  $("#btn-report").hidden = !init.canReport;
  checkUpdate(false);
  await loadClips();
  show(init.page === "settings" ? "settings" : "all");
})();
