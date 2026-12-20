"use strict";
// What the C# and the Go page share: the editor (a textarea over a highlighted copy of its text),
// the highlighters, the API calls and the state kept in the page's URL.

const $ = (id) => document.getElementById(id);
const escapeHtml = (s) => s.replace(/[&<>]/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;" })[c]);
const ms = (x) => x >= 1000 ? (x / 1000).toFixed(2) + " s" : Math.round(x) + " ms";

// --- Highlighters: a list of [regex, class] tried in order at each position (sticky regexes).
function rules(list) { return list.map(([re, cls]) => [new RegExp(re.source, "y" + re.flags), cls]); }
const csharpKeywords = "abstract|as|async|await|base|bool|break|byte|case|catch|char|checked|class|const|continue|decimal|default|delegate|do|double|dynamic|else|enum|event|explicit|extern|false|file|finally|fixed|float|for|foreach|get|global|goto|if|implicit|in|init|int|interface|internal|is|lock|long|nameof|namespace|new|nint|not|nuint|null|object|operator|out|override|params|partial|private|protected|public|readonly|record|ref|required|return|sbyte|scoped|sealed|set|short|sizeof|stackalloc|static|string|struct|switch|this|throw|true|try|typeof|uint|ulong|unchecked|unmanaged|unsafe|ushort|using|value|var|virtual|void|volatile|when|where|while|with|yield|and|or|let|from|select|orderby|group|into|join|on|equals|by|ascending|descending";
const goKeywords = "break|case|chan|const|continue|default|defer|else|fallthrough|for|func|go|goto|if|import|interface|map|package|range|return|select|struct|switch|type|var|true|false|nil|iota";
const goTypes = "any|bool|byte|comparable|complex64|complex128|error|float32|float64|int|int8|int16|int32|int64|rune|string|uint|uint8|uint16|uint32|uint64|uintptr";
const highlighters = {
  csharp: rules([
    [/\/\/[^\n]*/, "c"], [/\/\*[\s\S]*?(\*\/|$)/, "c"], [/#[a-z]+[^\n]*/, "p"],
    [/\$?@?"""[\s\S]*?("""|$)/, "s"], [/\$?@"(?:[^"]|"")*"?/, "s"], [/@?\$?"(?:[^"\\\n]|\\.)*"?/, "s"], [/'(?:[^'\\\n]|\\.)*'?/, "s"],
    [/0[xX][0-9a-fA-F_]+[uUlL]*|0[bB][01_]+|\d[\d_]*(\.\d+)?([eE][+-]?\d+)?[fFdDmMuUlL]*/, "n"],
    [new RegExp(`\\b(?:${csharpKeywords})\\b`), "k"], [/\b[A-Z]\w*/, "t"], [/[A-Za-z_]\w*(?=\s*[(<])/, "f"], [/[A-Za-z_]\w*/, ""],
  ]),
  go: rules([
    [/\/\/[^\n]*/, "c"], [/\/\*[\s\S]*?(\*\/|$)/, "c"], [/`[^`]*`?/, "s"], [/"(?:[^"\\\n]|\\.)*"?/, "s"], [/'(?:[^'\\\n]|\\.)*'?/, "s"],
    [/0[xX][0-9a-fA-F_]+|\d[\d_]*(\.\d+)?([eE][+-]?\d+)?i?/, "n"],
    [new RegExp(`\\b(?:${goKeywords})\\b`), "k"], [new RegExp(`\\b(?:${goTypes})\\b`), "t"], [/[A-Za-z_]\w*(?=\()/, "f"], [/[A-Za-z_]\w*/, ""],
  ]),
  il: rules([
    [/\/\/[^\n]*/, "c"], [/"(?:[^"\\\n]|\\.)*"/, "s"], [/IL_[0-9a-f]{4}/, "p"], [/\.[a-z][\w.]*/, "k"],
    [/\b(?:public|private|assembly|family|hidebysig|static|instance|specialname|rtspecialname|cil|managed|class|valuetype|void|int32|int64|bool|string|object|float64|float32|char|uint8|native|int|extends|auto|ansi|beforefieldinit|sealed|abstract|virtual|final|newslot|initonly|literal)\b/, "k"],
    [/(?<=: )[a-z][a-z0-9.]*(?:\.[a-z0-9]+)*/, "f"], [/\[[\w.]+\]/, "t"], [/-?\b\d+\b|0x[0-9a-f]+/, "n"], [/\w+/, ""],
  ]),
  asm: rules([
    [/;[^\n]*|\/\/[^\n]*/, "c"], [/^\S+:/m, "p"], [/\b[A-Z]_M\d+_IG\d+:?|\bG_M\d+_IG\d+:?/, "p"],
    [/(?<=^[ \t]+)[a-z][a-z0-9.]*/m, "f"], [/(?<=^\s*0x[0-9a-f]+ \d+ \([^)]*\)\s+)[A-Z][A-Z0-9.]*/m, "f"],
    [/#?-?0x[0-9a-fA-F]+|#-?\d+|\$-?\d+|\b\d+\b/, "n"], [/"[^"\n]*"/, "s"], [/\b[\w.]+/, ""],
  ]),
  syntax: rules([[/"(?:[^"\\\n]|\\.)*"/, "s"], [/\[\d+\.\.\d+\)/, "c"], [/\w+(?:Token|Keyword)\b/, "k"], [/\w+Trivia\b/, "c"], [/\w+/, "t"]]),
};

// Highlighted HTML of text, with the ranges in marks (start, end offsets) underlined as errors.
function highlight(text, language, marks = []) {
  const list = highlighters[language];
  const tokens = []; // [start, end, class]
  if (list) {
    for (let i = 0; i < text.length;) {
      let matched = false;
      for (const [re, cls] of list) {
        re.lastIndex = i;
        const m = re.exec(text);
        if (m && m[0].length > 0) { if (cls) tokens.push([i, i + m[0].length, cls]); i += m[0].length; matched = true; break; }
      }
      if (!matched) i++;
    }
  }
  const cuts = new Set([0, text.length]);
  for (const [s, e] of tokens) { cuts.add(s); cuts.add(e); }
  for (const [s, e] of marks) { cuts.add(Math.min(s, text.length)); cuts.add(Math.min(e, text.length)); }
  const points = [...cuts].sort((a, b) => a - b);
  let html = "", t = 0;
  for (let k = 0; k + 1 < points.length; k++) {
    const s = points[k], e = points[k + 1];
    while (t < tokens.length && tokens[t][1] <= s) t++;
    const cls = [];
    if (t < tokens.length && tokens[t][0] <= s) cls.push("tk-" + tokens[t][2]);
    if (marks.some(([ms, me]) => ms <= s && e <= me)) cls.push("squiggle");
    const part = escapeHtml(text.slice(s, e));
    html += cls.length ? `<span class="${cls.join(" ")}">${part}</span>` : part;
  }
  return html;
}

// --- The editor: line numbers, a highlighted layer, error lines and ranges, Tab and Ctrl+Enter.
class Editor {
  constructor(root, { language, tab, onRun, onFormat, onChange, lineErrors }) {
    this.language = language;
    this.tab = tab;
    this.lineErrors = lineErrors; // Go playground style: whole lines marked
    this.diagnostics = [];
    root.classList.add("editor");
    root.innerHTML = `<pre class="gutter" aria-hidden="true"></pre><div class="layers"><pre class="lines" aria-hidden="true"></pre><pre class="highlight" aria-hidden="true"></pre><textarea spellcheck="false" autocapitalize="off" autocomplete="off" wrap="off" aria-label="Code"></textarea></div>`;
    [this.gutter, , ] = root.children;
    const layers = root.querySelector(".layers");
    this.lines = layers.querySelector(".lines");
    this.highlight = layers.querySelector(".highlight");
    this.area = layers.querySelector("textarea");
    this.area.addEventListener("scroll", () => this.sync());
    this.area.addEventListener("keydown", (e) => {
      if (e.key === "Enter" && (e.ctrlKey || e.metaKey || e.shiftKey)) { e.preventDefault(); onRun?.(); return; }
      if ((e.key === "F" || e.key === "f") && e.altKey && e.shiftKey) { e.preventDefault(); onFormat?.(); return; }
      if (e.key === "Tab" && !e.shiftKey && !e.ctrlKey) {
        e.preventDefault();
        this.area.setRangeText(this.tab, this.area.selectionStart, this.area.selectionEnd, "end");
        this.area.dispatchEvent(new Event("input"));
      }
      if (e.key === "}" && this.area.selectionStart === this.area.selectionEnd) { // a closing brace on an empty line dedents it
        const { value, selectionStart: s } = this.area;
        const begin = value.lastIndexOf("\n", s - 1) + 1;
        const before = value.slice(begin, s);
        if (before.length > 0 && /^[ \t]+$/.test(before)) {
          e.preventDefault();
          const cut = before.endsWith(this.tab) ? this.tab.length : 1;
          this.area.setRangeText(before.slice(0, before.length - cut) + "}", begin, s, "end");
          this.area.dispatchEvent(new Event("input"));
          return;
        }
      }
      if (e.key === "Enter" && !e.ctrlKey && !e.metaKey) { // keep the line's indentation
        const { value, selectionStart: s, selectionEnd: t } = this.area;
        const line = value.slice(value.lastIndexOf("\n", s - 1) + 1, s);
        let indent = line.match(/^[ \t]*/)[0];
        if (/[{([]\s*$/.test(line)) indent += this.tab;
        e.preventDefault();
        this.area.setRangeText("\n" + indent, s, t, "end");
        this.area.dispatchEvent(new Event("input"));
      }
    });
    this.area.addEventListener("input", () => { this.diagnostics = []; this.render(); onChange?.(); });
  }
  get value() { return this.area.value; }
  set value(v) { this.area.value = v; this.diagnostics = []; this.render(); }
  setDiagnostics(list) { this.diagnostics = list; this.render(); }
  offset(line, column) {
    const lines = this.area.value.split("\n");
    let pos = 0;
    for (let i = 0; i < line - 1 && i < lines.length; i++) pos += lines[i].length + 1;
    return pos + column - 1;
  }
  goTo(line, column) {
    const pos = this.offset(line, column);
    this.area.focus();
    this.area.setSelectionRange(pos, pos);
  }
  render() {
    const text = this.area.value;
    const n = text.split("\n").length;
    const errors = new Map();
    for (const d of this.diagnostics) if (!errors.has(d.line) || d.severity === "error") errors.set(d.line, d.severity);
    let g = "", l = "";
    for (let i = 1; i <= n; i++) {
      const sev = errors.get(i);
      g += sev ? `<span class="${sev}">${i}</span>\n` : i + "\n";
      l += sev && this.lineErrors ? `<div class="line-${sev}"> </div>` : "<div> </div>";
    }
    this.gutter.innerHTML = g;
    this.lines.innerHTML = l;
    const marks = this.lineErrors ? [] : this.diagnostics.map((d) => {
      const s = this.offset(d.line, d.column);
      const e = Math.max(this.offset(d.endLine, d.endColumn), s + 1);
      return [s, e];
    });
    this.highlight.innerHTML = highlight(text, this.language, marks) + "\n ";
    this.sync();
  }
  sync() {
    const { scrollTop: y, scrollLeft: x } = this.area;
    this.gutter.scrollTop = y;
    this.highlight.style.transform = this.lines.style.transform = `translate(${-x}px, ${-y}px)`;
  }
}

// --- State in the URL: #language/view/build/base64url(code), the form older links have too.
function encodeCode(s) { return btoa(String.fromCharCode(...new TextEncoder().encode(s))).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, ""); }
function decodeCode(s) { const b = atob(s.replace(/-/g, "+").replace(/_/g, "/")); return new TextDecoder().decode(Uint8Array.from(b, (c) => c.charCodeAt(0))); }
function readHash() {
  const [language, view, build, src] = location.hash.slice(1).split("/");
  let code = null;
  if (src) { try { code = decodeCode(src); } catch { code = null; } }
  return { language, view, build, code };
}
function writeHash(language, view, build, code) {
  history.replaceState(null, "", "#" + [language, view, build, encodeCode(code)].join("/"));
  localStorage.setItem("pg:" + language, code);
}

async function post(path, body) {
  const res = await fetch(path, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) });
  if (!res.ok) throw new Error(`${res.status} ${res.statusText}`);
  return res.json();
}
async function examples(language) { return (await fetch("/api/examples/" + language)).json(); }

// The program's standard output with Dump()/Inspect() frames (RS title US type US text RS) as boxes.
function renderStdout(text) {
  const parts = [];
  const re = /\u001e([^\u001f\u001e]*)\u001f([^\u001f\u001e]*)\u001f([^\u001e]*)\u001e\n?/g;
  let last = 0, m;
  while ((m = re.exec(text))) {
    if (m.index > last) parts.push(document.createTextNode(text.slice(last, m.index)));
    const box = document.createElement("div");
    box.className = "inspect";
    const head = document.createElement("div");
    head.className = "inspect-head";
    head.textContent = m[1] ? `${m[1]} · ${m[2]}` : m[2];
    const body = document.createElement("div");
    body.className = "inspect-body";
    body.textContent = m[3];
    box.append(head, body);
    parts.push(box);
    last = re.lastIndex;
  }
  if (last < text.length) parts.push(document.createTextNode(text.slice(last)));
  return parts;
}
function span(text, cls) {
  const s = document.createElement("span");
  if (cls) s.className = cls;
  s.textContent = text;
  return s;
}

// A draggable split between two panes; vertical splits stack them.
function splitter(handle, container, vertical, key) {
  const saved = Number(localStorage.getItem(key));
  if (saved > 10 && saved < 90) container.style.setProperty("--split", saved + "%");
  handle.addEventListener("pointerdown", (e) => {
    handle.setPointerCapture(e.pointerId);
    const rect = container.getBoundingClientRect();
    const move = (ev) => {
      const f = vertical ? (ev.clientY - rect.top) / rect.height : (ev.clientX - rect.left) / rect.width;
      const pct = Math.min(85, Math.max(15, f * 100));
      container.style.setProperty("--split", pct + "%");
      localStorage.setItem(key, pct.toFixed(1));
    };
    const up = () => { handle.removeEventListener("pointermove", move); handle.removeEventListener("pointerup", up); };
    handle.addEventListener("pointermove", move);
    handle.addEventListener("pointerup", up);
  });
}

async function status() { return (await fetch("/api/status")).json(); }
