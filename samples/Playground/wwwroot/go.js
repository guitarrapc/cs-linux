"use strict";
// The Go page: an editor over an output pane, Run / Format / Share, and examples, in the manner of
// the Go Playground.

const output = $("output"), timing = $("timing"), kind = $("output-kind"), examplesBox = $("examples");
const editor = new Editor($("editor"), { language: "go", tab: "\t", lineErrors: true, onRun: () => run(), onFormat: () => format(), onChange: changed });
let list = [];
let pending = null, running = 0;

function save() { writeHash("go", kind.value, "debug", editor.value); hideShare(); }
function changed() {
  save();
  if (kind.value === "asm") { clearTimeout(pending); pending = setTimeout(run, 500); }
}

function showErrors(diagnostics, failure) {
  editor.setDiagnostics(diagnostics);
  output.replaceChildren(...diagnostics.map((d) => {
    const line = span(`./prog.go:${d.line}:${d.column}: ${d.message}\n`, "go-error");
    line.onclick = () => editor.goTo(d.line, d.column);
    return line;
  }), span("\n" + failure, "go-system"));
}

async function run() {
  const id = ++running;
  const asm = kind.value === "asm";
  $("run").disabled = true;
  if (!asm) { output.replaceChildren(span("Running in a cs-linux machine…", "go-system")); timing.textContent = ""; }
  const started = performance.now();
  try {
    const r = await post(asm ? "/api/view" : "/api/run", { language: "go", code: editor.value, release: false, view: "asm" });
    if (id !== running) return;
    if (r.diagnostics.length > 0) { showErrors(r.diagnostics, "Go build failed."); timing.textContent = r.compileMs ? `build ${ms(r.compileMs)}` : ""; return; }
    editor.setDiagnostics([]);
    if (asm) {
      output.innerHTML = highlight(r.text, "asm");
      timing.textContent = `go build -gcflags=-S for linux/arm64 · ${ms(performance.now() - started)}`;
      return;
    }
    const o = r.run;
    const end = o.error ? "\n" + o.error : o.exitCode === 0 ? "\nProgram exited." : `\nProgram exited: status ${o.exitCode}.`;
    output.replaceChildren(span(o.stdout), span(o.stderr, "go-stderr"), span(end, "go-system"));
    timing.textContent = o.elapsedMs
      ? `build ${ms(r.compileMs)} on the host · run ${ms(o.elapsedMs)} in the guest (restore ${ms(o.restoreMs)}) · ${ms(performance.now() - started)} in all`
      : "";
  } catch (e) {
    if (id === running) output.replaceChildren(span(String(e), "go-stderr"));
  } finally {
    if (id === running) $("run").disabled = false;
  }
}

async function format() {
  const r = await post("/api/format", { language: "go", code: editor.value, release: false });
  if (r.diagnostics.length > 0) { showErrors(r.diagnostics, "gofmt failed."); return; }
  if (r.text !== editor.value) {
    const { selectionStart } = editor.area;
    editor.value = r.text;
    editor.area.setSelectionRange(selectionStart, selectionStart);
    save();
  }
  editor.setDiagnostics([]);
}

function hideShare() { $("share-url").hidden = true; }
$("share").onclick = async () => {
  save();
  const box = $("share-url");
  box.value = location.href;
  box.hidden = false;
  box.focus();
  box.select();
  try { await navigator.clipboard?.writeText(location.href); } catch { /* the link is in the box */ }
};

$("run").onclick = () => { if (kind.value !== "run") { kind.value = "run"; save(); } run(); };
$("format").onclick = format;
kind.onchange = () => { save(); if (kind.value === "asm") run(); else output.replaceChildren(); };
examplesBox.onchange = () => {
  const e = list[Number(examplesBox.value)];
  if (!e) return;
  editor.value = e.code;
  save();
  output.replaceChildren();
  timing.textContent = "";
  if (kind.value === "asm") run();
};

splitter($("handle"), $("split"), true, "pg:go-split");

(async () => {
  const state = readHash();
  if (state.language === "csharp") { location.replace("/" + location.hash); return; }
  if (state.view === "asm") kind.value = "asm";
  list = await examples("go");
  examplesBox.replaceChildren(new Option("Examples…", ""), ...list.map((e, i) => new Option(e.name, String(i))));
  editor.value = state.language === "go" && state.code !== null ? state.code : localStorage.getItem("pg:go") ?? list[0]?.code ?? "";
  editor.area.setSelectionRange(0, 0);
  editor.area.focus();
  if (kind.value === "asm") run();
  const poll = async () => {
    try {
      const s = await status();
      $("version").textContent = s.go.error ? "Go unavailable" : (s.go.detail ?? "go") + " · linux/arm64";
      $("version").title = s.go.error ?? `Built by the host's ${s.go.detail}, run in a cs-linux machine (guest JIT ${s.jit}, ${s.timeoutSeconds} s limit)${s.go.ready ? "" : " · the sandbox is starting"}`;
      if (!s.go.ready && !s.go.error) setTimeout(poll, 1000);
    } catch { setTimeout(poll, 2000); }
  };
  poll();
})();
