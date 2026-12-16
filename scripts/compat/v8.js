// scripts/compat/guest.sh: hot code so V8 tiers up (Sparkplug, Maglev, TurboFan), deopts and rewrites its code,
// which the block JIT must notice. The line it prints is checked there.
function h(a){ let x = 2166136261 >>> 0; for (const v of a) { x ^= v & 0xff; x = Math.imul(x, 16777619) >>> 0; } return x; }
let out = [];
let s = 0; for (let i = 0; i < 3e7; i++) s = (s + i * i) % 1000003; out.push(s);
let f = 0; for (let i = 1; i < 5e6; i++) f += Math.sqrt(i) / i; out.push(f.toFixed(6));
const arr = Array.from({length: 200000}, (_, i) => (i * 2654435761) % 1000);
arr.sort((a, b) => a - b); out.push(h(arr));
let m = new Map(); for (let i = 0; i < 300000; i++) m.set('k' + (i % 5000), (m.get('k' + (i % 5000)) || 0) + i); out.push(h([...m.values()].map(v => v % 251)));
function poly(o){ return o.x + (o.y || 0); } let p = 0; for (let i = 0; i < 2e6; i++) p += poly(i % 3 ? {x: i} : {x: i, y: 1.5}); out.push(p);
let str = ''; for (let i = 0; i < 100000; i++) str += String.fromCharCode(65 + i % 26); out.push(h(Buffer.from(str)));
const re = /([a-z]+)(\d+)/g; let c = 0; for (let i = 0; i < 20000; i++) for (const mm of ('abc' + i + ' xyz' + (i*7)).matchAll(re)) c += mm[2].length; out.push(c);
out.push(JSON.stringify(JSON.parse(JSON.stringify({a: arr.slice(0, 50), b: {c: 'x'.repeat(10)}}))).length);
let big = 1n; for (let i = 1n; i < 300n; i++) big *= i; out.push(big.toString().length, Number(big % 1000003n));
const crypto = require('crypto'); out.push(crypto.createHash('sha256').update(str).digest('hex').slice(0, 16));
const zlib = require('zlib'); out.push(zlib.gunzipSync(zlib.gzipSync(Buffer.from(str))).length);
console.log(out.join(' '));
