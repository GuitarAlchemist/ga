# measured-guitar

Research prototype: a steel-string and a nylon-string guitar built from measurements of 326 real notes. The demo does not load it, and the shipped engine (`../../rust-engine`) is unchanged.

```sh
cd Experiments/Rust/guitar-web-wasm-demo/tools/measured-guitar
cargo test --release
cargo run --release -- data/steel.gag phrases/steel.tsv 10 steel.wav   # then listen to it
RUSTFLAGS="-C target-feature=+simd128" cargo build --release --lib --target wasm32-unknown-unknown
node wasm-check.mjs target/wasm32-unknown-unknown/release/measured_guitar.wasm data/steel.gag phrases/steel.tsv steel.wav
```

## How it works

- **Each measured note** is a sum of damped vibrations: 1 to 4 per partial, each with its frequency, decay, level and phase, plus the small pitch drop of a plucked string and up to 44 extra modes (body, other strings).
- **The first 0.3 s** also gets what that sum does not explain, a 4-bit copy of the recorded remainder. It holds 2 to 3 % of the energy of a 1.5 s note, and about 14 % of the first 50 ms. The rest of the sound is computed.
- **A fret that was not measured** borrows the nearest one on the same string and layer: the string partials move, the body modes stay, and levels follow one body curve estimated on all notes.
- **Velocity** picks one of three recorded layers. For nylon, the softest is fingerstyle and the other two are picked.

`src/lib.rs` has no dependency. The format of `data/*.gag` is `Guitar::parse`. `fit/build.py` makes the files from the recordings: nylon comes back byte for byte, steel within rounding (a phrase differs by 52 dB below the sound).

## Sources and licence

Both come from [Meta-open-sound](https://github.com/facebookincubator/Meta-open-sound) (Meta Platforms, Inc.), dedicated to the public domain under [CC0 1.0](https://creativecommons.org/publicdomain/zero/1.0/). No recording is stored here, only the data derived from the notes marked `table` in `fit/notes.tsv`.

| | Release | Archive SHA-256 |
|---|---|---|
| Steel | [`meta-steel-guitar-v1.0.0`](https://github.com/facebookincubator/Meta-open-sound/releases/tag/meta-steel-guitar-v1.0.0) | `caaa8a9c07217f4a82d1dfd9f5657c286155464b66bf4dd27797811c2558a909` |
| Nylon | [`meta-nylon-guitar-v1.0.1`](https://github.com/facebookincubator/Meta-open-sound/releases/tag/meta-nylon-guitar-v1.0.1) | `3bf96ab82c6577077135210fe1c8696dbb98a562bff2dafe0fe9cf8ba56ca0dc` |

## What was measured

**No human ear has judged these guitars.** An automatic judge did, once, on notes that were never read before its rules were frozen (`closed` in `fit/notes.tsv`). Three classifiers learned to tell real notes from imitations on the open notes, then sorted the closed ones; the worst of the three counts. 0.5 means that it guesses, 1 that it is never wrong. Known imitation: an earlier modal synthesis prototype, not in this repository. Real neighbour: the recording of a nearby fret, replayed at the right pitch, as a sampler would.

| | Steel, 43 closed notes | Nylon, 60 closed notes |
|---|---|---|
| Judge against the known imitation (must be ≥ 0.95) | 1.00 | 1.00 |
| Judge against a real neighbour (must be ≤ 0.70) | 0.64 | 0.61 |
| **Judge against the measured guitar (limit 0.70)** | **0.704: fails** | 0.690: passes |
| **Upper end of its 95 % interval (limit 0.80)** | **0.806: fails** | 0.772: passes |
| Accepted as real by the judge trained on the known imitation (≥ 90 %) | 95 % | 98 % |
| Median spectral gap to the real note: known imitation | 5.3 dB | 6.7 dB |
| Same gap: real neighbour | 3.9 dB | 2.9 dB |
| Same gap: measured guitar | 3.7 dB | 2.9 dB |

So nylon passes narrowly and **steel narrowly fails**. A judge that hesitates is not proof that two sounds are equal. The judge's masking noise was not seeded, so its third decimal would move on a new run. Frets 17 and up have never been read.

Cost, WebAssembly in Node on a cloud machine, six-string chord, per 128-frame block (budget 2,667 µs): about 71 µs during the attack and 27 µs after, 20 µs to start a note, with SIMD. Without SIMD it was about twice as slow. Not measured in a real browser audio thread. Native and WASM samples are identical on both phrases.

## Known limits

- One take per note: the same note always sounds the same.
- Mono, single notes only: no slides, hammer-ons, damped strokes or string-to-string resonance.
- One guitar of each kind, one microphone setup.
- Each data file is 1.2 to 1.6 MB.
