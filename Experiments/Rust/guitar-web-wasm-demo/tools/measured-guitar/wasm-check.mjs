// Same samples in WASM as natively on a phrase, and the cost of a six-string chord.
// node wasm-check.mjs <measured_guitar.wasm> <guitar.gag> <phrase.tsv> <native.wav from cargo run>
import { readFileSync } from 'node:fs';
import { performance } from 'node:perf_hooks';

const [wasm, data, phrase, wav] = process.argv.slice(2);
const SR = 48000, FRAMES = 128, f = Math.fround;
const hz = (n) => f(f(440) * f(2 ** f(f(f(n) - 69) / 12)));
const { instance } = await WebAssembly.instantiate(readFileSync(wasm), {});
const x = instance.exports;
const bytes = readFileSync(data);
const at = x.measured_alloc(bytes.length);
new Uint8Array(x.memory.buffer, at, bytes.length).set(bytes);
const t0 = performance.now();
const player = x.measured_init(at, bytes.length, SR);
const loadMs = performance.now() - t0;
if (!player) throw new Error('data file refused');
const buf = x.measured_alloc(FRAMES * 4);

const native = new Float32Array(new Uint8Array(readFileSync(wav).subarray(44)).buffer);
const notes = readFileSync(phrase, 'utf8').split('\n').filter((l) => l.trim() && l[0] !== '#')
  .map((l) => l.trim().split(/\s+/).map(Number)).sort((a, b) => a[0] - b[0]);
let k = 0, differ = 0, loudest = 0;
for (let b = 0; b < native.length / FRAMES; b++) {
  while (k < notes.length && f(f(notes[k][0]) * SR) <= b * FRAMES) {
    x.measured_note_on(player, notes[k][1], hz(notes[k][2]), notes[k][3]);
    k++;
  }
  x.measured_render(player, buf, FRAMES);
  const y = new Float32Array(x.memory.buffer, buf, FRAMES);
  for (let i = 0; i < FRAMES; i++) {
    if (y[i] !== native[b * FRAMES + i]) differ++;
    loudest = Math.max(loudest, Math.abs(y[i]));
  }
}

const pct = (t, q) => +[...t].sort((a, b) => a - b)[Math.floor(t.length * q)].toFixed(1);
const attack = [], sustain = [], starts = [];
for (let turn = 0; turn < 12; turn++) {
  let a = performance.now();
  [40, 47, 52, 56, 59, 64].forEach((n, s) => x.measured_note_on(player, s, hz(n), 0.6));
  starts.push((performance.now() - a) * 1000 / 6);
  for (let b = 0; b < 375; b++) {
    a = performance.now();
    x.measured_render(player, buf, FRAMES);
    (b < 40 ? attack : sustain).push((performance.now() - a) * 1000);
  }
}
console.log(JSON.stringify({
  samples: native.length, samples_that_differ: differ, peak: +loudest.toFixed(3),
  load_ms: +loadMs.toFixed(1), budget_us_per_block: Math.round(FRAMES / SR * 1e6),
  chord_first_100ms_us: { median: pct(attack, 0.5), p99: pct(attack, 0.99) },
  chord_after_us: { median: pct(sustain, 0.5), p99: pct(sustain, 0.99) },
  note_start_us_median: pct(starts, 0.5), wasm_bytes: readFileSync(wasm).length, data_bytes: bytes.length,
}, null, 1));
if (differ || loudest < 0.01) process.exit(1);
