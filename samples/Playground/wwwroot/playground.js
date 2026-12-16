"use strict";

const $ = (id) => document.getElementById(id);
const code = $("code"), gutter = $("gutter"), output = $("output"), diagnosticsList = $("diagnostics");
const language = $("language"), build = $("build"), view = $("view");
const views = {
  csharp: [["run", "Run"], ["il", "IL"], ["csharp", "C#"], ["lowered", "C# (lowered)"], ["jitasm", "JIT Asm (arm64)"]],
  go: [["run", "Run"], ["asm", "Asm (arm64)"]],
};
let errorLines = new Set();
let pending = null;

// --- State in the URL: #lang/view/build/base64(code), like a shareable link.
function encode(s) { return btoa(String.fromCharCode(...new TextEncoder().encode(s))).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, ""); }
function decode(s) { const b = atob(s.replace(/-/g, "+").replace(/_/g, "/")); return new TextDecoder().decode(Uint8Array.from(b, (c) => c.charCodeAt(0))); }
function saveState() {
  const hash = [language.value, view.value, build.value, encode(code.value)].join("/");
  history.replaceState(null, "", "#" + hash);
  localStorage.setItem("pg:" + language.value, code.value);
}
async function loadState() {
  const [lang, v, b, src] = location.hash.slice(1).split("/");
  if (lang in views) language.value = lang;
  if (b) build.value = b;
  fillViews(v);
  if (src) { try { code.value = decode(src); } catch { code.value = ""; } }
  else code.value = localStorage.getItem("pg:" + language.value) ?? await sample();
}
async function sample() { return (await fetch("/api/sample/" + language.value)).text(); }
function fillViews(selected) {
  view.replaceChildren(...views[language.value].map(([v, t]) => new Option(t, v)));
  if (views[language.value].some(([v]) => v === selected)) view.value = selected;
  $("format").hidden = language.value !== "go";
  build.parentElement.hidden = language.value === "go";
}

// --- Editor: line numbers, tab key, error marks.
function renderGutter() {
  const n = code.value.split("\n").length;
  let html = "";
  for (let i = 1; i <= n; i++) html += errorLines.has(i) ? `<span class="err">${i}</span>\n` : i + "\n";
  gutter.innerHTML = html;
  gutter.scrollTop = code.scrollTop;
}
code.addEventListener("scroll", () => { gutter.scrollTop = code.scrollTop; });
code.addEventListener("keydown", (e) => {
  if (e.key === "Enter" && (e.ctrlKey || e.metaKey)) { e.preventDefault(); run(); return; }
  if (e.key === "Tab" && !e.shiftKey) {
    e.preventDefault();
    const { selectionStart: s, selectionEnd: t } = code;
    code.setRangeText(language.value === "go" ? "\t" : "    ", s, t, "end");
    code.dispatchEvent(new Event("input"));
  }
});
code.addEventListener("input", () => {
  renderGutter();
  saveState();
  // Views other than Run follow the code as it is typed.
  if (view.value !== "run") { clearTimeout(pending); pending = setTimeout(run, 500); }
});
function goTo(line, column) {
  const lines = code.value.split("\n");
  let pos = 0;
  for (let i = 0; i < line - 1 && i < lines.length; i++) pos += lines[i].length + 1;
  pos += column - 1;
  code.focus();
  code.setSelectionRange(pos, pos);
}

function showDiagnostics(list) {
  errorLines = new Set(list.filter((d) => d.severity === "error").map((d) => d.line));
  diagnosticsList.replaceChildren(...list.map((d) => {
    const li = document.createElement("li");
    li.className = d.severity;
    li.textContent = `(${d.line},${d.column}): ${d.severity} ${d.id === "go" ? "" : d.id + ": "}${d.message}`;
    li.onclick = () => goTo(d.line, d.column);
    return li;
  }));
  renderGutter();
}
function show(parts) {
  output.replaceChildren(...parts.filter(([t]) => t).map(([text, cls]) => {
    const span = document.createElement("span");
    if (cls) span.className = cls;
    span.textContent = text;
    return span;
  }));
}
const ms = (x) => x >= 1000 ? (x / 1000).toFixed(2) + " s" : Math.round(x) + " ms";

// --- Run or show a view.
let running = 0;
async function run() {
  const id = ++running;
  const body = { language: language.value, code: code.value, release: build.value === "release", view: view.value };
  $("run").disabled = view.value === "run";
  if (view.value === "run") show([["Running…", "note"]]);
  const started = performance.now();
  try {
    const res = await fetch(view.value === "run" ? "/api/run" : "/api/view", {
      method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body),
    });
    if (id !== running) return;
    if (!res.ok) throw new Error(`${res.status} ${res.statusText}`);
    const r = await res.json();
    showDiagnostics(r.diagnostics);
    const failed = r.diagnostics.some((d) => d.severity === "error");
    if (view.value !== "run") {
      show(failed ? [["The program does not compile.", "note"]] : [[r.text]]);
      $("timing").textContent = `${ms(performance.now() - started)} round trip`;
      return;
    }
    if (failed) { show([["The program does not compile.", "note"]]); $("timing").textContent = `compile ${ms(r.compileMs)}`; return; }
    const o = r.run;
    const exit = o.error ? "" : o.exitCode === 0 ? "\nProgram exited." : `\nProgram exited with code ${o.exitCode}.`;
    show([[o.stdout], [o.stderr, "stderr"], [o.error ? "\n" + o.error : exit, "note"]]);
    $("timing").textContent = o.elapsedMs
      ? `compile ${ms(r.compileMs)} on the host · run ${ms(o.elapsedMs)} in the guest (restore ${ms(o.restoreMs)}) · ${ms(performance.now() - started)} round trip`
      : `compile ${ms(r.compileMs)}`;
  } catch (e) {
    if (id === running) show([[String(e), "stderr"]]);
  } finally {
    if (id === running) $("run").disabled = false;
  }
}

$("run").onclick = () => { if (view.value !== "run") view.value = "run"; saveState(); run(); };
view.onchange = () => { saveState(); run(); };
build.onchange = () => { saveState(); if (view.value !== "run") run(); };
language.onchange = async () => {
  fillViews("run");
  code.value = localStorage.getItem("pg:" + language.value) ?? await sample();
  showDiagnostics([]);
  show([]);
  $("timing").textContent = "";
  saveState();
};
$("format").onclick = async () => {
  const res = await fetch("/api/format", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ language: language.value, code: code.value, release: false }) });
  const r = await res.json();
  showDiagnostics(r.diagnostics);
  if (r.diagnostics.length === 0) { code.value = r.text; renderGutter(); saveState(); }
};
$("share").onclick = async () => {
  saveState();
  await navigator.clipboard?.writeText(location.href);
  $("share").textContent = "Copied";
  setTimeout(() => { $("share").textContent = "Share"; }, 1500);
};

async function pollStatus() {
  try {
    const s = await (await fetch("/api/status")).json();
    const l = language.value === "go" ? s.go : s.cSharp;
    const el = $("status");
    el.className = "status " + (l.ready ? "ready" : "wait");
    el.textContent = l.error ? l.error
      : l.ready ? `guest ready · ${language.value === "go" ? "base system" : l.detail} · guest JIT ${s.jit} · ${s.timeoutSeconds} s limit`
      : "guest starting…";
    const pending = [s.cSharp, s.cSharpJitAsm, s.go].some((x) => !x.ready && !x.error);
    if (pending) setTimeout(pollStatus, 1000);
  } catch { setTimeout(pollStatus, 2000); }
}
language.addEventListener("change", pollStatus);

loadState().then(() => { renderGutter(); pollStatus(); if (view.value !== "run") run(); });
