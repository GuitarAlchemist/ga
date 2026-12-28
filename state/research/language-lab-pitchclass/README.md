# Language lab: pitch-class canonicalization

**Status:** research-only; draft. No production dependency, build target, index or runtime change. The goal is to compare executable regressions and proof obligations, not replace C# or declare one language faster.

## Contract

GA main `03ff662504b73548fd759e63e88935a05225d8a2`, [`PitchClassSetId.cs`](https://github.com/GuitarAlchemist/ga/blob/03ff662504b73548fd759e63e88935a05225d8a2/Common/GA.Domain.Core/Theory/Atonal/PitchClassSetId.cs), Git blob `60be130747378ea6c5b45fcdbb82393e5738311f`. This is a 12-bit mask, with signed transposition normalized modulo 12; inversion maps pitch class `p` to `-p mod 12`. Tn and TnI use the smallest packed ID, not compactness-based normal form or chord-voicing identity. The oracle enumerates individual set members instead of rotating the packed mask. No audio or repertoire.

`fixtures.json` documents the fixture bank (the two harnesses enumerate the constants directly rather than load that file): 4,096 masks, 24 signed shifts, two extreme signed shifts and four invalid masks. The C# console invokes the existing GA domain assembly rather than copying its implementation. Blood translates the arithmetic as an independent research implementation; the mask predicate is tested separately and callers must validate before passing a mask to `rotate`. Rattle is a narrower, unexecuted scalar transport theorem draft, not a third implementation of the full fixture bank.

## Observed results (2026-12-28)

| Check | C# actual GA domain DLL | Blood VM | Rattle |
|---|---:|---:|---|
| 98,304 signed transpositions | PASS | PASS | Not run |
| 8,192 extreme signed transpositions | PASS | PASS | Not run |
| 4,096 inversions / 8,192 prime forms | PASS | PASS | Not run |
| Four invalid mask checks | PASS (constructor) | PASS (predicate) | Out of scope |
| Tn / TnI class counts | 352 / 224 | 352 / 224 | Not run |
| Forced TnI-to-Tn regression | Not rerun this turn | RED (2/2 tests fail), restored GREEN (2/2 pass) | Not run |

C# ran on Windows, .NET 10 target, using an existing domain DLL from an earlier coupon build with the exact same source blob above; no full current-main rebuild. The tested DLL SHA-256 is `130414740769dba13e61d8f715bd507d072b26606651cd956b72a24075bc4479`. The DLL is deliberately not distributed; the console checks behavior, not executable provenance, so verify the intended build independently before replay. Blood ran on Linux under official v0.0.25 (`427981f4d5a53da52eaa1f70b75170bd23c2de46`), executable SHA-256 `1b4f8035447afe307ce1c48239579948ddab8b0014e09f44661e7eafd63192de`. Native compilation could not run because Clang 16+ was unavailable. Rattle's existing compiler was inaccessible in the authorized environment, so no theorem, proof or binary claim is made. End-to-end test timing and reflection execution timing from different machines are not comparable; no performance ranking.

## Reproduce

From this directory, with a previously built matching GA domain DLL and its dependencies in `GA_DOMAIN_DIR`, no new NuGet packages are needed:

```sh
dotnet build csharp/Coupon.csproj -c Release --configfile csharp/NuGet.Config -p:NuGetAudit=false -p:UseSharedCompilation=false -m:1 -nodeReuse:false
dotnet csharp/bin/Release/net10.0/Coupon.dll "$GA_DOMAIN_DIR"
```

The local `Directory.Build.*` files isolate this optional console from a parent build. Do not add it to the GA solution by default.

With an independently acquired, verified Blood 0.0.25 installation (see [official release](https://github.com/anomalyco/blood/releases/tag/v0.0.25)) and a fresh scratch database, run:

```sh
cd blood
blood --db /tmp/ga-language-lab-readonly-input --frozen test --engine vm
blood --db /tmp/ga-language-lab-readonly-input --frozen check
```

The actual mutation changes `if a < b { a } else { b }` in `prime` to `a`. Apply on a disposable copy, run the same test, then restore and rerun. Expected witnesses `13 != 11` and `145 != 137`, actual logs in `evidence/`. The latter reflects the major/minor triad distinction under Tn but equivalence under TnI.

Rattle drafts in `rattle/` derive from a prior GA coupon. They normalize `u8` before arithmetic and propose two universal scalar obligations (directed interval under joint transport and transposition reversal). The bundled proof and mutation recipes are **NOT_RUN**. Future review must verify exact compiler/toolchain, theorem and typing stages and actual proof-failure mutations before extending to packed-set refinement. No private compiler, binary or third-party install script is distributed.

## Next gate

Keep C# as product implementation. Blood is an optional independent finite-oracle and mutation experiment. Obtain Rattle proof evidence and extend it to the same mask semantics; compare same-host native modes only after runtime and compiler prerequisites exist. Do not infer chatbot quality, voicing safety, index equivalence or general verification from this bounded coupon.
