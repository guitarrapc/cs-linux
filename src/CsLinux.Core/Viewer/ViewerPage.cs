namespace CsLinux.Viewer;

/// <summary>The page <see cref="DisplayViewer"/> serves: a canvas, the keyboard and the pointer over a WebSocket.</summary>
internal static class ViewerPage
{
    public const string Html = """
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>cslinux display</title>
<style>
  html, body { margin: 0; height: 100%; background: #111; color: #bbb; font: 13px system-ui, sans-serif; overflow: hidden; }
  #wrap { position: absolute; inset: 0 0 22px 0; display: flex; align-items: center; justify-content: center; }
  #screen { background: #000; outline: none; image-rendering: auto; }
  #desk { position: absolute; inset: 0 0 22px 0; display: none; overflow: hidden; background: #1e1f22; }
  #bar { position: absolute; left: 0; right: 0; bottom: 0; height: 22px; line-height: 22px; padding: 0 8px; background: #1b1b1b; white-space: nowrap; overflow: hidden; }
</style>
</head>
<body>
<div id="wrap"><canvas id="screen" width="640" height="480" tabindex="0"></canvas></div>
<div id="desk"></div>
<div id="bar">connecting…</div>
<script>
"use strict";
const canvas = document.getElementById("screen");
const ctx = canvas.getContext("2d", { alpha: false });
const bar = document.getElementById("bar");
// What the machine has (the first input message says): until then a VA connection waits, so its
// host knows whether to hand pictures to the virtio-gpu renderer.
let has3d = false, machineKnown;
const machine = new Promise((r) => { machineKnown = r; });
let ws = null, mode = { w: 0, h: 0 }, open = 0, hasSound = false, audio = null, audioAt = 0, frames = 0, lastStat = performance.now(), fps = 0;
const KEYBOARD = 1, MOUSE = 2, TABLET = 4;

// Linux key codes by KeyboardEvent.code (a US-layout PC keyboard).
const KEYS = (() => {
  const m = {
    Escape: 1, Minus: 12, Equal: 13, Backspace: 14, Tab: 15, BracketLeft: 26, BracketRight: 27, Enter: 28,
    ControlLeft: 29, Semicolon: 39, Quote: 40, Backquote: 41, ShiftLeft: 42, Backslash: 43, Comma: 51,
    Period: 52, Slash: 53, ShiftRight: 54, NumpadMultiply: 55, AltLeft: 56, Space: 57, CapsLock: 58,
    NumLock: 69, ScrollLock: 70, Numpad7: 71, Numpad8: 72, Numpad9: 73, NumpadSubtract: 74, Numpad4: 75,
    Numpad5: 76, Numpad6: 77, NumpadAdd: 78, Numpad1: 79, Numpad2: 80, Numpad3: 81, Numpad0: 82,
    NumpadDecimal: 83, IntlBackslash: 86, F11: 87, F12: 88, IntlRo: 89, NumpadEnter: 96, ControlRight: 97,
    NumpadDivide: 98, PrintScreen: 99, AltRight: 100, Home: 102, ArrowUp: 103, PageUp: 104, ArrowLeft: 105,
    ArrowRight: 106, End: 107, ArrowDown: 108, PageDown: 109, Insert: 110, Delete: 111, AudioVolumeMute: 113,
    AudioVolumeDown: 114, AudioVolumeUp: 115, NumpadEqual: 117, Pause: 119, NumpadComma: 121, IntlYen: 124,
    MetaLeft: 125, MetaRight: 126, ContextMenu: 127,
  };
  "1234567890".split("").forEach((d, i) => (m["Digit" + d] = 2 + i));
  [["QWERTYUIOP", 16], ["ASDFGHJKL", 30], ["ZXCVBNM", 44]].forEach(([keys, base]) =>
    keys.split("").forEach((k, i) => (m["Key" + k] = base + i)));
  for (let i = 1; i <= 10; i++) m["F" + i] = 58 + i;
  for (let i = 13; i <= 24; i++) m["F" + i] = 170 + i;
  return m;
})();
// What the console gets for a key while no program has the keyboard open.
const CONSOLE_KEYS = {
  Enter: "\r", Backspace: "\x7f", Tab: "\t", Escape: "\x1b", ArrowUp: "\x1b[A", ArrowDown: "\x1b[B",
  ArrowRight: "\x1b[C", ArrowLeft: "\x1b[D", Home: "\x1b[H", End: "\x1b[F", Delete: "\x1b[3~",
  PageUp: "\x1b[5~", PageDown: "\x1b[6~", Insert: "\x1b[2~",
};

function send(type, ...fields) {
  if (!ws || ws.readyState !== 1) return;
  const b = new ArrayBuffer(1 + fields.reduce((n, [size]) => n + size, 0));
  const v = new DataView(b);
  v.setUint8(0, type);
  let o = 1;
  for (const [size, value, signed] of fields) {
    if (size === 1) v.setUint8(o, value);
    else if (signed) v.setInt16(o, value, true);
    else v.setUint16(o, value, true);
    o += size;
  }
  ws.send(b);
}
const sendText = (s) => { if (ws && ws.readyState === 1) { const t = new TextEncoder().encode(s); const b = new Uint8Array(1 + t.length); b[0] = 6; b.set(t, 1); ws.send(b); } };

function status() {
  const parts = [];
  if (hasWindows) {
    const n = wl ? wl.windows().length : 0;
    parts.push(wl ? `Wayland: ${n} window${n === 1 ? "" : "s"}` : wlWhat || "Wayland: loading");
    if (hasSound) parts.push(!audio || audio.state !== "running" ? "sound: click the desktop to turn it on" : "sound: on");
    // GL apps on Wayland render through virtio-gpu 3D (their buffers are GPU resources), not
    // through the --gl forwarder, whose clients are counted apart when there are any.
    if (has3d) {
      const g = new Set(wlGpu.values()).size;
      parts.push(`GL: ${g} window${g === 1 ? "" : "s"}`);
    }
    if (gl && gl.mine.size) parts.push("GL forwarder: " + gl.mine.size + " clients");
    else if (glLoading && !gl && glWhat) parts.push(glWhat);
    bar.textContent = parts.join("  ·  ");
    return;
  }
  parts.push(mode.w ? `${mode.w}x${mode.h} · ${fps} updates/s` : "no picture yet: waiting for a program to open /dev/fb0");
  parts.push(open & KEYBOARD ? "keyboard: guest" : "keyboard: console");
  if (hasSound) parts.push(!audio || audio.state !== "running" ? "sound: click the picture to turn it on" : "sound: on");
  if (glLoading) parts.push(gl ? "GL: " + gl.mine.size + " clients" : glWhat || "GL: loading");
  if (open & TABLET) parts.push("pointer: tablet");
  else if (open & MOUSE) parts.push(document.pointerLockElement === canvas ? "mouse: locked (Esc frees it)" : "mouse: click the picture to lock");
  bar.textContent = parts.join("  ·  ");
}

function fit() {
  const wrap = document.getElementById("wrap").getBoundingClientRect();
  const w = mode.w || 640, h = mode.h || 480;
  const scale = Math.min(wrap.width / w, wrap.height / h);
  canvas.style.width = Math.floor(w * scale) + "px";
  canvas.style.height = Math.floor(h * scale) + "px";
}
addEventListener("resize", fit);

function onMessage(ev) {
  const v = new DataView(ev.data);
  switch (v.getUint8(0)) {
    case 1:
      mode = { w: v.getUint16(1, true), h: v.getUint16(3, true) };
      if (mode.w) { canvas.width = mode.w; canvas.height = mode.h; }
      ctx.fillStyle = "#000"; ctx.fillRect(0, 0, canvas.width, canvas.height);
      if (gpuR) gpuR.drawFrame(ctx, true);
      fit(); status();
      break;
    case 2: {
      const count = v.getUint16(1, true);
      let o = 3;
      for (let i = 0; i < count; i++) {
        const x = v.getUint16(o, true), y = v.getUint16(o + 2, true), w = v.getUint16(o + 4, true), h = v.getUint16(o + 6, true);
        o += 8;
        const n = w * h;
        const src = new Uint32Array(ev.data.slice(o, o + n * 4));
        o += n * 4;
        // B, G, R, X in memory (little-endian 0xXXRRGGBB) to R, G, B, A (0xAABBGGRR).
        for (let j = 0; j < n; j++) {
          const p = src[j];
          src[j] = 0xff000000 | (p & 0x0000ff00) | ((p & 0xff) << 16) | ((p >>> 16) & 0xff);
        }
        ctx.putImageData(new ImageData(new Uint8ClampedArray(src.buffer), w, h), x, y);
      }
      frames++;
      break;
    }
    case 3:
      open = v.getUint8(1);
      hasSound = v.byteLength > 2 && v.getUint8(2) === 1;
      has3d = v.byteLength > 3 && v.getUint8(3) === 1;
      if (v.byteLength > 4 && v.getUint8(4) === 1 && !hasWindows) startWindows();
      machineKnown();
      if (!(open & MOUSE) && document.pointerLockElement === canvas) document.exitPointerLock();
      status();
      break;
    case 4:
      play(v);
      break;
    case 5:
      glData(new Uint8Array(ev.data, 1));
      break;
    case 6:
      glReset();
      break;
    case 7:
      vaOpen(v.getUint32(1, true));
      break;
    case 9: {
      const c = vaConns.get(v.getUint32(1, true));
      if (c) c.push(new Uint8Array(ev.data.slice(5)));
      break;
    }
    case 10: {
      const c = vaConns.get(v.getUint32(1, true));
      if (c) c.end();
      break;
    }
    case 11:
      gpuRequest(ev.data, v);
      break;
    case 13:
      wlOpen(v.getUint32(1, true));
      break;
    case 14: {
      const c = wlConns.get(v.getUint32(1, true));
      if (c) c.push(new Uint8Array(ev.data.slice(5)));
      break;
    }
    case 15: {
      const c = wlConns.get(v.getUint32(1, true));
      if (c) c.end();
      break;
    }
    case 16: {
      const w = shmWait.get(v.getUint32(1, true));
      if (w) { shmWait.delete(v.getUint32(1, true)); w(v.getInt32(5, true), new Uint8Array(ev.data, 9)); }
      break;
    }
  }
}

// virtio-gpu 3D (--gpu with --gl): unkernel's GpuRenderer (bundled in /unkernel.js) runs the
// guest's virtio-gpu commands on the shared virglrenderer and presents the scanout here; the
// host sends each command in order and gets the answers of the ones it waits for.
let gpuR = null, gpuLoading = null;
function gpuRenderer() {
  return gpuLoading ??= import("/unkernel.js").then((m) => {
    const r = new m.GpuRenderer(() => loadVirgl().then((c) => ({ gpu: c.gpu, gl: c.gl })), { log: (s) => console.log(s) });
    r.onFrame = () => {
      const s = r.scanout;
      if (!s) return;
      if (canvas.width !== s.width || canvas.height !== s.height) { canvas.width = s.width; canvas.height = s.height; fit(); }
      if (r.drawFrame(ctx, true)) frames++;
    };
    gpuR = cslinux.gpu = r;
    return r;
  });
}
const gpuQueue = [];
let gpuBusy = false;
function gpuRequest(buf, v) {
  gpuQueue.push([buf, v]);
  if (!gpuBusy) gpuRun();
}
// In order: the renderer module loads once, then every request goes to it as it came.
async function gpuRun() {
  gpuBusy = true;
  const r = gpuR ?? await gpuRenderer();
  while (gpuQueue.length) {
    const [buf, v] = gpuQueue.shift();
    const op = v.getUint8(1), seq = v.getUint32(2, true), n = v.getUint32(6, true);
    const cmd = new Uint8Array(buf, 10, n), readLen = v.getUint32(10 + n, true);
    const data = buf.byteLength > 14 + n ? new Uint8Array(buf, 14 + n) : undefined;
    const req = { cmd, data, readLen: readLen || undefined };
    try {
      if (op === 2) {
        r.start();
        r.init.then((init) => gpuReady(init), (e) => console.error("gpu:", e));
      } else if (op === 3) r.reset();
      else if (op === 0) r.post(req);
      else Promise.resolve(r.call(req)).then((x) => gpuReply(seq, x.code, x.data), () => gpuReply(seq, 0x1200));
    } catch (e) {
      console.error("gpu:", e);
      if (op === 1) gpuReply(seq, 0x1200);
    }
  }
  gpuBusy = false;
}
function gpuReply(seq, code, data) {
  if (!ws || ws.readyState !== 1) return;
  const b = new Uint8Array(9 + (data ? data.length : 0));
  b[0] = 11;
  const dv = new DataView(b.buffer);
  dv.setUint32(1, seq, true);
  dv.setUint32(5, code, true);
  if (data) b.set(data, 9);
  ws.send(b);
}
function gpuReady(init) {
  if (!ws || ws.readyState !== 1) return;
  let n = 1 + 4 + 4 + init.formats.length * 4;
  for (const c of init.capsets) n += 12 + c.data.length;
  const b = new Uint8Array(n), dv = new DataView(b.buffer);
  b[0] = 12;
  let o = 1;
  dv.setUint32(o, init.capsets.length, true); o += 4;
  for (const c of init.capsets) {
    dv.setUint32(o, c.id, true); dv.setUint32(o + 4, c.version, true); dv.setUint32(o + 8, c.data.length, true); o += 12;
    b.set(c.data, o); o += c.data.length;
  }
  dv.setUint32(o, init.formats.length, true); o += 4;
  for (const f of init.formats) { dv.setUint32(o, f, true); o += 4; }
  ws.send(b);
}

// Guest video decoding (--va): the guest's VA-API driver connects over vsock; each connection
// is opened here and served by unkernel's VaHost (js/core/va.ts, bundled in /unkernel.js), which
// decodes the pictures with WebCodecs and answers on the same connection.
const vaConns = new Map();
const cslinux = globalThis.cslinux = {};
let vaHost = null, vaListen = null;
function vaOpen(id) {
  const conn = vsockConn(id, vaConns, 9, 10);
  const serve = () => { if (vaListen) vaListen(conn); else conn.reset(); };
  if (vaHost) return serve();
  vaHost = machine.then(() => import("/unkernel.js")).then(async (m) => {
    if (typeof VideoDecoder !== "function") throw new Error("no WebCodecs VideoDecoder in this browser");
    const vsock = { listen(port, accept) { vaListen = accept; return { close() { vaListen = null; } }; } };
    // With virtio-gpu 3D the pictures go straight into the guest's GL resources (zero copy). The
    // host takes the renderer only when it is made, and a guest may decode before its first GL
    // use (vainfo, a player started before the compositor), so the renderer is made now.
    // Exposed for checking from DevTools: cslinux.va.stats, cslinux.gpu.stats.
    const gpu = has3d ? gpuR ?? await gpuRenderer() : undefined;
    cslinux.va = new m.VaHost(vsock, {}, (s) => console.log(s), gpu);
  }).catch((e) => { console.error("va:", e); });
  vaHost.then(serve);
}

// Wayland windows (--display=window): the guest's wland relay (wlandr, started at boot for
// kw.wayland=1) dials vsock port 1023; its connection is opened here and served by wland's
// compositor (wland.js and wland.wasm, bundled), which shows each app's window in #desk. The
// relay sends the id of each app's shm buffer (a /dev/kwshm export), whose pixels this page
// reads from the host per commit (message 15), and, with virtio-gpu 3D, the virtio-gpu
// resource of each GL app's buffer, which the page's GpuRenderer draws.
let hasWindows = false, wl = null, wlWhat = "", wlNext = null;
const wlConns = new Map(), wlReady = [];
// The surfaces whose last buffer was a GPU one, with the window each belongs to.
const wlGpu = new Map();
function trackGpu(ev) {
  const key = ev.conn + ":" + ev.surface, n = wlGpu.size, root = ev.conn + ":" + ev.root;
  const before = wlGpu.get(key);
  if (ev.type === "commit" && ev.format === "gpu") wlGpu.set(key, root);
  else if (ev.type === "commit" || ev.type === "destroy") wlGpu.delete(key);
  else if (ev.type === "disconnect") { for (const k of wlGpu.keys()) if (k.startsWith(ev.conn + ":")) wlGpu.delete(k); }
  else if (ev.type === "close") wlGpu.clear();
  else return;
  if (wlGpu.size !== n || wlGpu.get(key) !== before) status();
}
const shmWait = new Map();
let shmSeq = 0;
function wlOpen(id) {
  const conn = vsockConn(id, wlConns, 13, 14);
  if (wlNext) { const r = wlNext; wlNext = null; r(conn); } else wlReady.push(conn);
}
// The relay's connections, one after another (it dials again after a drop).
const wlStreams = {
  [Symbol.asyncIterator]() {
    return { next: () => wlReady.length ? Promise.resolve({ value: wlReady.shift(), done: false })
      : new Promise((r) => { wlNext = (c) => r({ value: c, done: false }); }) };
  },
};
function shmRead(id, reads) {
  if (!ws || ws.readyState !== 1) return Promise.reject(new Error("the viewer is disconnected"));
  const seq = ++shmSeq >>> 0;
  const b = new Uint8Array(11 + reads.length * 12), dv = new DataView(b.buffer);
  b[0] = 15;
  dv.setUint32(1, seq, true); dv.setUint32(5, id, true); dv.setUint16(9, reads.length, true);
  reads.forEach((r, i) => { dv.setBigUint64(11 + i * 12, BigInt(r.offset), true); dv.setUint32(19 + i * 12, r.dst.length, true); });
  ws.send(b);
  return new Promise((resolve, reject) => shmWait.set(seq, (status, bytes) => {
    if (status < 0) return reject(new Error(`shm ${id}: errno ${-status}`));
    let o = 0;
    for (const r of reads) { r.dst.set(bytes.subarray(o, o + r.dst.length)); o += r.dst.length; }
    resolve();
  }));
}
function startWindows() {
  hasWindows = true;
  document.getElementById("wrap").style.display = "none";
  const desk = document.getElementById("desk");
  desk.style.display = "block";
  desk.addEventListener("pointerdown", startAudio, true);
  desk.addEventListener("keydown", startAudio, true);
  machine.then(() => import("/wland.js")).then(async (m) => {
    const XRGB8888 = 0x34325258, XBGR8888 = 0x34324258;
    const gpu = has3d ? gpuR ?? await gpuRenderer() : null;
    let keymap;
    try { keymap = m.layoutKeymap(KEYMAP_LAYOUT); } catch { keymap = undefined; }
    wl = cslinux.wland = await m.createWland({
      container: desk,
      link: m.createStreamLink(wlStreams),
      wasm: "/wland.wasm",
      keymap,
      decorations: "client",
      buffers: {
        open: (h) => { if (h.kind !== "kwshm") throw new Error("not a kwshm buffer"); return h.id; },
        read: (id, offset, dst) => shmRead(id, [{ offset, dst }]),
        readv: (id, reads) => shmRead(id, reads),
        close() {},
      },
      // GL apps' buffers: a virtio-gpu resource the page's renderer holds (Mesa's virgl uses offset 0).
      gpu: gpu ? {
        resolve: (ref) => ref.offset ? null : gpu.image(ref.resource, {
          width: ref.width, height: ref.height,
          opaque: ref.format === XRGB8888 || ref.format === XBGR8888,
          flipY: (ref.flags & 1) !== 0,
        }),
        release: (image) => image.close?.(),
      } : undefined,
      onWindowsChange: () => status(),
      interactive: (ev, press) => wlDrag(ev, press),
      onEvent: (ev) => { trackGpu(ev); if (ev.type === "commit" && (ev.role === 2 || ev.role === 4)) cropSurface(ev); }, // subsurface, popup
    });
    keepTicking();
    status();
  }).catch((e) => { wlWhat = "Wayland: " + e.message; console.error("wland:", e); status(); });
}
// An app's move or resize (its title bar or border, xdg_toplevel.move/.resize): the window
// follows the pointer from the press that started it. wland's own grab starts from where the
// pointer is when the request arrives, which a slow guest asks for late: the window would trail
// the pointer by the distance moved meanwhile.
let wlPointer = null;
document.addEventListener("pointermove", (e) => { wlPointer = e; }, true);
function wlDrag(ev, press) {
  if (ev.type !== "move" && ev.type !== "resize") return false;
  const win = wl.view.window(ev.conn, ev.surface);
  if (!win || win.maximized || win.fullscreen) return false;
  const grab = wl.input.grab(press.pointerId, { onEnd: () => end() });
  if (!grab.active) return true;
  wl.view.raise(ev.conn, ev.surface);
  const el = win.element, edges = ev.type === "resize" ? ev.edges : 0;
  const l0 = el.offsetLeft, t0 = el.offsetTop, w0 = el.offsetWidth, h0 = el.offsetHeight;
  let w = w0, h = h0, queued = false;
  const place = (x, y) => { el.style.left = `${x}px`; el.style.top = `${Math.max(0, y)}px`; wl.engine.setWindowPosition(ev.conn, ev.surface, x, Math.max(0, y)); };
  const resize = () => { queued = false; wl.engine.requestResize(ev.conn, ev.surface, w, h); };
  const follow = (e) => {
    if (e.pointerId !== press.pointerId) return;
    const dx = e.clientX - press.clientX, dy = e.clientY - press.clientY;
    if (!edges) return place(l0 + dx, t0 + dy);
    w = Math.max(80, w0 + (edges & 8 ? dx : edges & 4 ? -dx : 0));
    h = Math.max(60, h0 + (edges & 2 ? dy : edges & 1 ? -dy : 0));
    if (edges & 5) place(edges & 4 ? l0 + w0 - w : l0, edges & 1 ? t0 + h0 - h : t0);
    if (!queued) { queued = true; requestAnimationFrame(resize); }
  };
  const end = () => {
    document.removeEventListener("pointermove", follow, true);
    document.body.style.cursor = "";
    if (edges) resize();
  };
  document.addEventListener("pointermove", follow, true);
  document.body.style.cursor = edges ? `${{ 1: "n", 2: "s", 4: "w", 8: "e", 5: "nw", 9: "ne", 6: "sw", 10: "se" }[edges] ?? ""}-resize` : "grabbing";
  if (wlPointer) follow(wlPointer);
  return true;
}
// A subsurface or popup whose buffer is taller or wider than the surface (Chromium keeps the
// buffer of its address bar suggestions and menus at the largest size and crops it with
// wp_viewport.set_source): wland scales the whole buffer into the surface, as it does not apply
// the source rectangle, which squashes the list. Show the buffer at its size and clip it to the
// surface instead: the top-left crop these apps ask for. Only when one side matches, so a
// viewport that scales a buffer (a video player's, both sides by the same factor) stays as is.
function cropSurface(ev) {
  const canvas = wl.view.canvas(ev.conn, ev.surface);
  if (!canvas) return;
  const k = devicePixelRatio || 1, bw = ev.width / k, bh = ev.height / k;
  const lw = ev.logicalWidth, lh = ev.logicalHeight;
  const same = (a, b) => Math.abs(a - b) < 0.5;
  const crops = (same(bw, lw) && bh > lh + 0.5) || (same(bh, lh) && bw > lw + 0.5);
  canvas.style.width = `${crops ? bw : lw}px`;
  canvas.style.height = `${crops ? bh : lh}px`;
  canvas.style.clipPath = crops ? `inset(0 ${bw - lw}px ${bh - lh}px 0)` : "";
}
// The apps keep running while the page is hidden (another tab, a covered or minimized window),
// as they do on the full-screen display: wland would tell them they are suspended and stops
// its frame loop with requestAnimationFrame, so a video in the guest would stall. A worker's
// timer, which the browser does not throttle like the page's own, drives the loop meanwhile.
function keepTicking() {
  const onVisibility = () => { if (document.hidden) wl.engine.setSuspended(false); };
  document.addEventListener("visibilitychange", onVisibility);
  onVisibility();
  const src = "setInterval(() => postMessage(0), 16);";
  const worker = new Worker(URL.createObjectURL(new Blob([src], { type: "text/javascript" })));
  worker.onmessage = () => { if (document.hidden) wl.engine.tick(performance.now()); };
}
// The keyboard layout the apps get: what the browser says, else US (wland's built-in layouts).
const KEYMAP_LAYOUT = (navigator.language || "").toLowerCase().startsWith("ja") ? "jp" : "us";

// A guest vsock connection served by this page: the host's messages for it arrive through
// push() and end(); what the page writes goes back as dataType, and closing sends closeType.
function vsockConn(id, map, dataType, closeType) {
  let ctl;
  const sendClose = () => { if (ws && ws.readyState === 1) { const b = new Uint8Array(5); b[0] = closeType; new DataView(b.buffer).setUint32(1, id, true); ws.send(b); } };
  const conn = {
    readable: new ReadableStream({ start(c) { ctl = c; } }),
    writable: new WritableStream({
      write(chunk) {
        if (!ws || ws.readyState !== 1) throw new Error("the viewer is disconnected");
        const b = new Uint8Array(5 + chunk.length);
        b[0] = dataType;
        new DataView(b.buffer).setUint32(1, id, true);
        b.set(chunk, 5);
        ws.send(b);
      },
      close() { sendClose(); map.delete(id); },
      abort() { sendClose(); map.delete(id); },
    }),
    close() { sendClose(); map.delete(id); try { ctl.close(); } catch {} },
    reset() { sendClose(); map.delete(id); try { ctl.error(new Error("reset")); } catch {} },
    push(b) { try { ctl.enqueue(b); } catch {} },
    end() { map.delete(id); try { ctl.close(); } catch {} },
  };
  map.set(id, conn);
  return conn;
}

// Guest GL (--gl): the guest's vtest forwarder streams its clients' commands here, framed as
// unkernel's StreamHost (js/core/gl-stream.ts) reads them: u32 length, u32 client id, u8 type
// (1 open, 2 data, 3 close, 4 ready, 5 log), payload. virglrenderer (unkernel's virgl.mjs,
// loaded from this server on the first stream) runs them on this page's WebGL2.
const MUX = { OPEN: 1, DATA: 2, CLOSE: 3, READY: 4, LOG: 5 };
let gl = null;        // { renderer, mine: stream id -> renderer id, routes: renderer id -> stream id }
let glLoading = null;
let glQueue = [];     // stream bytes that came before the renderer
let glBuf = new Uint8Array(1 << 16), glR = 0, glW = 0;
let glNext = 1, glBusy = null, glGen = 0, glWhat = "";

function glFrame(type, id, payload) {
  const n = 5 + (payload ? payload.length : 0);
  const b = new Uint8Array(1 + 4 + n);
  const v = new DataView(b.buffer);
  b[0] = 8;
  v.setUint32(1, n, true);
  v.setUint32(5, id, true);
  b[9] = type;
  if (payload) b.set(payload, 10);
  if (ws && ws.readyState === 1) ws.send(b);
}

// The virglrenderer module and its WebGL2 context, shared by the vtest path and virtio-gpu 3D
// (as unkernel's GlLoader shares them).
let virglCore = null;
function loadVirgl() {
  return virglCore ??= (async () => {
    const mod = await import("/virgl.mjs");
    const M = await mod.default({ print: (s) => console.log("virgl:", s), printErr: (s) => console.log("virgl:", s), locateFile: (p) => p.endsWith(".wasm") ? "/virgl.wasm" : p });
    const attrs = { alpha: false, depth: false, stencil: false, antialias: false, powerPreference: "high-performance" };
    if (M.virgl.gpu && M.virgl.gpu.blit) Object.assign(attrs, { alpha: true, premultipliedAlpha: true, preserveDrawingBuffer: false });
    const glc = new OffscreenCanvas(1, 1).getContext("webgl2", attrs);
    if (!glc) throw new Error("no WebGL2 here");
    M.virgl.init(glc);
    return { M, gl: glc, gpu: M.virgl.gpu };
  })();
}

async function glLoad() {
  const { M, gl: ctx2 } = await loadVirgl();
  const renderer = new M.virgl.Renderer(ctx2);
  glWhat = await renderer.init();
  const g = { renderer, mine: new Map(), routes: new Map() };
  renderer.onreply = (rid, bytes) => { const id = g.routes.get(rid); if (id !== undefined) glFrame(MUX.DATA, id, bytes); };
  renderer.onclose = (rid) => { const id = g.routes.get(rid); if (id === undefined) return; g.routes.delete(rid); g.mine.delete(id); glFrame(MUX.CLOSE, id); };
  return g;
}

// A new stream: every client of the old one is gone; the forwarder waits for READY.
function glReset() {
  glGen++;
  if (gl) {
    for (const rid of gl.mine.values()) gl.renderer.close(rid);
    gl.mine.clear(); gl.routes.clear();
  }
  glQueue = []; glR = glW = 0; glBusy = null;
  if (!gl && !glLoading) {
    glLoading = glLoad().then((g) => { gl = g; status(); glPump(); },
      (e) => { glWhat = "GL: " + (e && e.message || e); console.error(e); status(); });
  }
  glFrame(MUX.READY, 0);
  status();
}

function glData(bytes) {
  glQueue.push(bytes.slice());
  glPump();
}

// Feeds whole messages to the renderer; a busy renderer (a promise from feed) holds the rest.
async function glPump() {
  if (!gl || glBusy) return;
  const gen = glGen;
  while (glQueue.length) {
    const chunk = glQueue.shift();
    if (glW + chunk.length > glBuf.length) {
      glBuf.copyWithin(0, glR, glW); glW -= glR; glR = 0;
      if (glW + chunk.length > glBuf.length) {
        const b = new Uint8Array(Math.max(glBuf.length * 2, glW + chunk.length));
        b.set(glBuf.subarray(0, glW)); glBuf = b;
      }
    }
    glBuf.set(chunk, glW); glW += chunk.length;
    while (glW - glR >= 4) {
      const n = new DataView(glBuf.buffer, glR, 4).getUint32(0, true);
      if (n < 5) { console.error("GL stream: frame of", n, "bytes"); ws.close(); return; }
      if (glW - glR - 4 < n) break;
      const m = glBuf.slice(glR + 4, glR + 4 + n);
      glR += 4 + n;
      if (glR === glW) glR = glW = 0;
      const id = new DataView(m.buffer).getUint32(0, true), type = m[4], payload = m.subarray(5);
      const rid = gl.mine.get(id);
      if (type === MUX.OPEN && rid === undefined) {
        const r = glNext++;
        gl.mine.set(id, r); gl.routes.set(r, id);
        gl.renderer.open(r);
      } else if (type === MUX.DATA && rid !== undefined) {
        const busy = gl.renderer.feed(rid, payload);
        if (busy) {
          glBusy = busy;
          await busy;
          if (gen !== glGen) return;
          glBusy = null;
        }
      } else if (type === MUX.CLOSE && rid !== undefined) {
        gl.mine.delete(id); gl.routes.delete(rid);
        gl.renderer.close(rid);
      } else if (type === MUX.LOG) {
        console.log("gl:", new TextDecoder().decode(payload));
      }
    }
  }
}

// Sound: browsers start it only after a click or a key press on the page. Each chunk is
// scheduled right after the previous one; when the queue grows past half a second (the
// guest's clock runs ahead of the audio device's), chunks are dropped to catch up.
function startAudio() {
  if (!hasSound) return;
  if (!audio) audio = new AudioContext();
  if (audio.state !== "running") audio.resume().then(status);
}
function play(v) {
  if (!audio || audio.state !== "running") return;
  const rate = v.getUint32(1, true), channels = v.getUint8(5), bits = v.getUint8(6);
  const bytes = v.byteLength - 8, frames = Math.floor(bytes / (channels * bits / 8));
  if (!frames || rate < 3000 || rate > 768000) return;
  const now = audio.currentTime;
  if (audioAt < now) audioAt = now + 0.05;
  if (audioAt - now > 0.5) return;
  const buf = audio.createBuffer(channels, frames, rate);
  for (let c = 0; c < channels; c++) {
    const out = buf.getChannelData(c);
    for (let i = 0; i < frames; i++) {
      const k = i * channels + c;
      out[i] = bits === 16 ? v.getInt16(8 + k * 2, true) / 32768 : (v.getUint8(8 + k) - 128) / 128;
    }
  }
  const src = audio.createBufferSource();
  src.buffer = buf;
  src.connect(audio.destination);
  src.start(audioAt);
  audioAt += frames / rate;
}

function connect() {
  ws = new WebSocket(`ws://${location.host}/ws`);
  ws.binaryType = "arraybuffer";
  ws.onopen = () => { status(); canvas.focus(); };
  ws.onmessage = onMessage;
  ws.onclose = () => { bar.textContent = "disconnected: the machine stopped or the server went away (reload to retry)"; };
}

canvas.addEventListener("keydown", (e) => {
  startAudio();
  if (open & KEYBOARD) {
    const code = KEYS[e.code];
    if (code) { send(1, [2, code], [1, 1]); e.preventDefault(); }
    return;
  }
  // The console: text and the usual control sequences.
  if (e.ctrlKey && !e.altKey && e.key.length === 1) {
    const c = e.key.toLowerCase().charCodeAt(0);
    if (c >= 97 && c <= 122) { sendText(String.fromCharCode(c - 96)); e.preventDefault(); }
    return;
  }
  if (CONSOLE_KEYS[e.key] !== undefined) { sendText(CONSOLE_KEYS[e.key]); e.preventDefault(); }
  else if (e.key.length === 1 && !e.metaKey) { sendText(e.key); e.preventDefault(); }
});
canvas.addEventListener("keyup", (e) => {
  const code = KEYS[e.code];
  if (code) { send(1, [2, code], [1, 0]); e.preventDefault(); }
});
canvas.addEventListener("blur", () => send(7));

const BUTTONS = [0x110, 0x112, 0x111];
function position(e) {
  const r = canvas.getBoundingClientRect();
  const x = Math.min(65535, Math.max(0, Math.floor((e.clientX - r.left) / r.width * 65536)));
  const y = Math.min(65535, Math.max(0, Math.floor((e.clientY - r.top) / r.height * 65536)));
  send(2, [2, x], [2, y]);
}
canvas.addEventListener("mousemove", (e) => {
  if (open & TABLET) position(e);
  else if ((open & MOUSE) && document.pointerLockElement === canvas) send(5, [2, e.movementX, true], [2, e.movementY, true]);
});
canvas.addEventListener("mousedown", (e) => {
  canvas.focus();
  startAudio();
  if (!(open & TABLET) && (open & MOUSE) && document.pointerLockElement !== canvas) { canvas.requestPointerLock(); return; }
  if (open & TABLET) position(e);
  if (BUTTONS[e.button]) send(3, [2, BUTTONS[e.button]], [1, 1]);
  e.preventDefault();
});
addEventListener("mouseup", (e) => { if (BUTTONS[e.button]) send(3, [2, BUTTONS[e.button]], [1, 0]); });
canvas.addEventListener("contextmenu", (e) => e.preventDefault());
let wheel = 0;
canvas.addEventListener("wheel", (e) => {
  wheel += e.deltaMode === 0 ? e.deltaY / 100 : e.deltaY;
  const clicks = Math.trunc(wheel);
  if (clicks) { send(4, [2, -clicks, true], [2, 0, true]); wheel -= clicks; }
  e.preventDefault();
}, { passive: false });
document.addEventListener("pointerlockchange", status);

// Picture updates a second (a still picture sends none).
setInterval(() => {
  const now = performance.now();
  fps = Math.round(frames * 1000 / (now - lastStat)); frames = 0; lastStat = now;
  if (ws && ws.readyState === 1) status();
}, 1000);
fit();
connect();
</script>
</body>
</html>
""";
}
