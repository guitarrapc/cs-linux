"use strict";
// The C# page: code on the left, results on the right (the program's output, or what the compiler
// and the guest's JIT made of it), in the manner of SharpLab.

const output = $("output"), timing = $("timing"), diagnosticsList = $("diagnostics"), examplesBox = $("examples");
const views = [
  ["run", "Run", null], ["syntax", "Syntax tree", "syntax"], ["il", "IL", "il"], ["csharp", "C#", "csharp"],
  ["lowered", "Lowered C#", "csharp"], ["jitasm", "JIT Asm", "asm"],
];
let view = "run", build = "debug";
let list = [], pending = null, running = 0;
const editor = new Editor($("editor"), { language: "csharp", tab: "    ", onRun: () => runProgram(), onFormat: () => format(), onChange: changed });

function save() { writeHash("csharp", view, build, editor.value); }
function changed() {
  save();
  showDiagnostics([]);
  // The views other than Run follow the code as it is typed.
  if (view !== "run") { clearTimeout(pending); pending = setTimeout(refresh, 400); }
}

function setView(v) {
  view = views.some(([id]) => id === v) ? v : "run";
  for (const b of $("views").children) b.setAttribute("aria-selected", String(b.dataset.value === view));
  $("build").classList.toggle("disabled", view === "syntax");
}
function setBuild(b) {
  build = b === "release" ? "release" : "debug";
  for (const x of $("build").children) x.setAttribute("aria-checked", String(x.dataset.value === build));
}

function showDiagnostics(diagnostics) {
  editor.setDiagnostics(diagnostics);
  diagnosticsList.replaceChildren(...diagnostics.map((d) => {
    const li = document.createElement("li");
    li.className = d.severity;
    li.innerHTML = `<span class="where">(${d.line},${d.column})</span> <span class="sev">${d.severity} ${escapeHtml(d.id)}</span> `;
    li.append(d.message);
    li.onclick = () => editor.goTo(d.line, d.column);
    return li;
  }));
}

function note(text) { output.replaceChildren(span(text, "note")); }

async function refresh() {
  const id = ++running;
  const started = performance.now();
  const body = { language: "csharp", code: editor.value, release: build === "release", view };
  const isRun = view === "run";
  $("run").disabled = true;
  output.classList.add("busy");
  if (isRun) { note("Running in a cs-linux machine…"); timing.textContent = ""; }
  try {
    const r = await post(isRun ? "/api/run" : "/api/view", body);
    if (id !== running) return;
    showDiagnostics(r.diagnostics);
    const failed = r.diagnostics.some((d) => d.severity === "error");
    if (!isRun) {
      if (failed) { note("The program does not compile."); timing.textContent = ""; return; }
      const lang = views.find(([v]) => v === view)[2];
      const pre = document.createElement("pre");
      pre.className = "code";
      pre.innerHTML = highlight(r.text, lang === "syntax" ? "syntax" : lang);
      output.replaceChildren(pre);
      timing.textContent = `${ms(performance.now() - started)}${view === "jitasm" ? " · the guest's RyuJIT, compiled without running the program" : ""}`;
      return;
    }
    if (failed) { note("The program does not compile."); timing.textContent = `compile ${ms(r.compileMs)}`; return; }
    const o = r.run;
    const end = o.error ? o.error : o.exitCode === 0 ? "Exit code 0" : `Exit code ${o.exitCode}`;
    const out = document.createElement("pre");
    out.className = "run";
    out.append(...renderStdout(o.stdout), span(o.stderr, "stderr"));
    output.replaceChildren(out, span(end, o.error || o.exitCode !== 0 ? "exit bad" : "exit"));
    timing.textContent = o.elapsedMs
      ? `compile ${ms(r.compileMs)} on the host · run ${ms(o.elapsedMs)} in the guest (restore ${ms(o.restoreMs)}) · ${ms(performance.now() - started)} in all`
      : `compile ${ms(r.compileMs)}`;
  } catch (e) {
    if (id === running) output.replaceChildren(span(String(e), "stderr"));
  } finally {
    if (id === running) { $("run").disabled = false; output.classList.remove("busy"); }
  }
}
function runProgram() { if (view !== "run") setView("run"); save(); refresh(); }

async function format() {
  const r = await post("/api/format", { language: "csharp", code: editor.value, release: false });
  if (r.diagnostics.length > 0) { showDiagnostics(r.diagnostics); return; }
  if (r.text !== editor.value) {
    const { selectionStart } = editor.area;
    editor.value = r.text;
    editor.area.setSelectionRange(selectionStart, selectionStart);
    save();
    if (view !== "run") refresh();
  }
}

$("views").replaceChildren(...views.map(([id, title]) => {
  const b = document.createElement("button");
  b.dataset.value = id;
  b.setAttribute("role", "tab");
  b.textContent = title;
  if (id === "jitasm") b.title = "arm64 code from the guest's .NET JIT";
  b.onclick = () => { setView(id); save(); if (id === "run") output.replaceChildren(); else refresh(); };
  return b;
}));
for (const b of $("build").children) b.onclick = () => { setBuild(b.dataset.value); save(); if (view !== "run" && view !== "syntax") refresh(); };
$("run").onclick = runProgram;
$("format").onclick = format;
$("share").onclick = async () => {
  save();
  try { await navigator.clipboard.writeText(location.href); $("share").textContent = "Copied"; }
  catch { prompt("Link to this program", location.href); }
  setTimeout(() => { $("share").textContent = "Share"; }, 1500);
};
examplesBox.onchange = () => {
  const e = list[Number(examplesBox.value)];
  examplesBox.value = "";
  if (!e) return;
  editor.value = e.code;
  showDiagnostics([]);
  save();
  if (view === "run") output.replaceChildren(); else refresh();
};
splitter($("handle"), $("split"), false, "pg:cs-split");

(async () => {
  const state = readHash();
  if (state.language === "go") { location.replace("/go/" + location.hash); return; }
  setView(state.view === "lowered" || views.some(([v]) => v === state.view) ? state.view : "run");
  setBuild(state.build);
  list = await examples("csharp");
  examplesBox.replaceChildren(new Option("Examples…", ""), ...list.map((e, i) => new Option(e.name, String(i))));
  editor.value = state.language === "csharp" && state.code !== null ? state.code : localStorage.getItem("pg:csharp") ?? list[0]?.code ?? "";
  editor.area.setSelectionRange(0, 0);
  editor.area.focus();
  if (view !== "run") refresh();
  const poll = async () => {
    try {
      const s = await status();
      const el = $("status");
      const ready = s.cSharp.ready, error = s.cSharp.error;
      el.className = "status " + (error ? "bad" : ready ? "ready" : "wait");
      el.textContent = error ?? (ready ? `${s.cSharp.detail} · guest JIT ${s.jit} · ${s.timeoutSeconds} s limit` : "the .NET guest is starting…");
      el.title = s.cSharpJitAsm.ready ? "Both .NET guests are ready" : s.cSharpJitAsm.error ?? "the JIT Asm guest is starting";
      if ([s.cSharp, s.cSharpJitAsm].some((x) => !x.ready && !x.error)) setTimeout(poll, 1000);
    } catch { setTimeout(poll, 2000); }
  };
  poll();
})();
