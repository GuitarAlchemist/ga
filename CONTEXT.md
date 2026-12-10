# CONTEXT — ga domain glossary

> The shared language of the GuitarAlchemist (ga) repo. `/grill-with-docs` grows
> this lazily as terms get resolved; `/improve-codebase-architecture`, `/diagnose`,
> and `/tdd` read it so their output uses **our** words. This is a **seed** — add
> terms when a real ambiguity is resolved, not speculatively.

## What ga is

The GuitarAlchemist product: a .NET (C#/F#) + React codebase for **music theory**,
**voicings**, and **RAG**-backed chord/scale intelligence, with a chatbot and the
Prime Radiant visualization. Sibling of **ix** (ML/governance), **tars** (grammar),
and **Demerzel** (governance). Cross-repo collaboration is via JSON-on-disk
contracts (see `docs/contracts/`).

## Architecture invariant

**Five-layer model**, strict bottom-up dependency (see `docs/architecture/layers.md`):
Core → Domain → Analysis → AI/ML (layer 4) → Orchestration (layer 5). AI code lives
at layer 4, orchestration at 5; never in lower layers.

## Core terms (seed)

- **Voicing** — a fingered chord shape on the fretboard. Voicing-specific display
  names (e.g. `Dsus4`) live in **`DisplayName`**, not `CanonicalName`.
- **OPTIC-K** — the mmap voicing index schema (built by ix's `ix-voicings`/`ix-optick`,
  consumed here); current schema is v1.8 (`optk-v4-pp-r`).
- **Chord recognizer** — ranking is **PC-set-only**; bass lives only in the slash
  suffix, never in the ranking.
- **Chatbot routing** — **embedding-first** (15s query-embed timeout); don't tune
  skill keyword gates to fix routing.
- **Chat intake seam** — the single host-neutral entry (`IChatIntake`, layer 5
  `GA.Business.Core.Orchestration`) every GaApi chat transport crosses. Owns
  *validate → concurrency-gate → history-normalize → orchestrate* on an **opaque
  session id** and returns a typed result (`Ok | Rejected | Busy`). What it does
  **not** own is the giveaway: session-id *resolution* (HTTP signed cookie, or
  SignalR `ConnectionId`), history *storage*, and response *framing* stay in the
  per-transport **thin adapter** — the seam never touches `HttpContext` nor emits
  an SSE byte. The plumbing it dedupes (validate, gate) was genuinely copy-pasted;
  **session handling was divergent, not duplicated** (cookie vs ConnectionId vs
  none), so the seam normalizes it to the opaque-id *contract* rather than unifying
  the mechanics. Canonical host is **GaApi**; `GaChatbot.Api` and `GA.AI.Service`
  are retired (`docs/adr/0005-gaapi-single-canonical-chat-host.md`). Supersedes
  GaApi's thin `IChatApplicationService`/`HarmonicChatApplicationService` wrapper.
- **dev-data middleware** — the `/dev-data/*` Vite endpoints powering the dashboard
  (`demos.guitaralchemist.com/test#dev/...`); dev-server-only (stripped by `vite build`).
- **Prime Radiant** — the 3D governance/assumption-graph visualization.
- **Governance gate** — the single authority answering "may this loop/skill/overseer
  act right now?", owned by `Scripts/Governance.psm1` (`Test-GovernanceGate`). Folds the
  cross-repo HALT-ALL marker (`~/.demerzel/HALT-ALL`) and the per-repo
  `state/.loop-halted` kill switch into one fail-closed verdict, honoring every
  obligation in the overseer-halt-marker contract (unknown `schema_version` →
  halt; expired → fall through; `exempt_agents`; `scope`). Built on **`Test-Contract`**
  (same module) — the reusable "validate JSON against `docs/contracts/*.schema.json`"
  primitive. Consumers (the loop skills, `dev-process-overseer.ps1`) cross this seam
  rather than re-parsing the marker.
- **Weighted partition cosine** — the OPTIC-K similarity score: `Σ weight[p]·cosine(a[p], b[p])`
  over the similarity partitions of two **raw** vectors. Owned by `EmbeddingSchema`
  (`WeightedPartitionCosine`); equals the dot product of the two **compact** vectors
  (`ExtractCompact`, per-partition L2 × √weight) by construction — corpus build, query encode,
  and the CPU/GPU scorers all cross these layout operations rather than re-deriving offsets/weights.
- **Voicing search strategy** — an interchangeable retrieval backend behind `IVoicingSearchStrategy`.
  Three exist: **OPTK-mmap** (`OptickSearchStrategy`) is the **production default** whenever the index
  file is present; **CPU-Parallel** and **GPU** (ILGPU) are the fallback / explicit-opt-in pair. They
  are *not* equivalent — see *metadata-filter parity*.
- **Metadata-filter parity** — the invariant that the **CPU and GPU** strategies apply the *same
  filter predicate*, so the same voicings **pass the filter** for a given `VoicingSearchFilters`. Owned
  by the shared `VoicingFilterEngine`, the single metadata predicate both cross. **Predicate parity, not
  result-set parity:** the strategies *score* differently (`TextEmbedding ?? Embedding` + symbolic
  boosting on CPU; musical `Embedding` on GPU), so a score-ordered `Take(limit)` returns different
  top-K subsets once survivors exceed `limit`. The guarantee is "same candidates pass the filter," not
  "same voicings returned." **Scoped to CPU↔GPU by design:** OPTK-mmap honors only the filters its index
  carries (chord-quality, instrument, MIDI range) and is *excluded* from parity — its reduced filter set
  is **index-bound, not a bug**. A strategy declares what it cannot honor via `IVoicingSearchStrategy` so
  the gap is observable (telemetry `dropped`), never silent. See
  `docs/adr/0002-voicing-filter-parity-cpu-gpu-only.md`.
- **Metadata filter vs comfort filter** — two filter seams with **opposite unknown-bias**, deliberately.
  A **metadata filter** reads a stored attribute and is *strict*: a voicing missing the attribute
  **fails** the filter (`VoicingFilterEngine`). A **comfort filter** (`MinComfortScore`,
  `MustBeErgonomic`) is *analysis-derived* from the diagram via the biomechanical analyzer and is
  *lenient*: a voicing whose diagram can't be parsed **passes** (don't punish what we couldn't
  analyze). The comfort predicate is a shared seam every strategy crosses, not a GPU-only step.
- **Prime form vs normal form (atonal)** — two different canonicalizations, often confused. **Prime
  form** = the minimal-packed-id representative, owned by `PitchClassSetId`: `PrimeForm` folds in
  transposition *and* inversion (the OPTIC / set-class representative, what `PitchClassSet.PrimeForm`
  and `SetClass` use); `TranspositionPrimeForm` folds in transposition only (the OPTC / "Tn-type"
  representative, what `TranspositionClass` uses). **Normal form** (`PitchClassSet.ToNormalForm`) is a
  *separate* idea — canonicalize by interval-span compactness, which can pick a different rotation than
  minimal id. The elementary id ops (complement, inverse, M5/M7, transpose) also live on
  `PitchClassSetId` — it is the single canonicalization authority; the value types delegate.

- **Quality snapshot envelope** — the canonical dashboard tile shape
  (`domain`, `emitted_at`, `metric_name`, `metric_value`, `oracle_status`, `summary`;
  `docs/contracts/quality-snapshot.schema.json`, owned by ix, vendored here). Producers
  MAY add domain-specific fields. **Snapshot registry**
  (`state/quality/.snapshot-registry.json`) is the **opt-in** seam declaring which
  `state/quality/<domain>/` dirs emit envelopes; `Scripts/validate-quality-snapshots.ps1`
  validates only those (via `Test-Contract`), so baselines, `SCHEMA.json`, SAE artifacts,
  and lens sidecars are excluded by design rather than false-failing. A `FAIL` is a real
  producer gap (not yet emitting the envelope), not noise.

- **Chord classification engine** — the single layer-3 authority (`GA.Domain.Services`,
  `ChordClassificationEngine.Classify(ChordClassificationContext) → IReadOnlyList<string>`) for
  **mood / style / genre / flavour** tags. Replaces three divergent taggers that disagreed on the
  *same chord* — `VoicingTagEnricher` and `VoicingHarmonicAnalyzer.GenerateSemanticTags` (runtime)
  and `InterpretationService.GenerateSemanticTags` (corpus, layer 4). Canonical basis = the
  register-aware `VoicingTagEnricher` rules, **one rule per tag** (e.g. `melancholy = minor &&
  midiMean<60`, not the conflicting `consonance>0.6` / name-substring variants), ≤2 mood tags, plus
  the name/quality long-tail the metric rules can't express (iconic chords, `dim`→tense, modal
  flavour). Emits **only `SymbolicTagRegistry`-known names** (asserted via `GetBitIndex`), so a typo
  can't silently produce a tag that fires no SYMBOLIC bit — the gap the 2026-04-18 diagnostic found.
  **Structural** tags (`wide/close-voicing`, `register:*`, shell, drop2/3) are *not* its job — they
  stay with `VoicingPhysicalAnalyzer`. Staged: slice 1 unifies the two runtime taggers (layer-3, no
  re-index); slice 2 repoints the corpus tagger (OPTIC-K re-index, instrument SYMBOLIC density).
  Campaign-2 slice C2-#2; grilling resolved 2026-06-24.

## Conventions

See `CLAUDE.md` for authoritative build/convention rules and the layer model.

## Cloud development and quality vocabulary

- **Deep module** — concentrates behavior behind a small interface; depth is leverage for callers and locality for maintainers, not a line-count ratio. A **seam** is where the interface lives and substitution is meaningful. An **adapter** satisfies that interface. See Matt Pocock's [codebase-design](https://github.com/mattpocock/skills/tree/main/skills/engineering/codebase-design); use `improve-codebase-architecture` for existing modules and `tdd` for behavior through the seam.
- **Work lane** — a bounded source and test scope inside the monorepo, not a deployment or repository. GA's proposed six lanes cover theory, instrument/fretboard, OPTIC-K/search, chatbot, audio/performance, and UI/3D; shared seams require integration review. See #994.
- **Musical state vs observation** — a versioned explicit fact or unknown (with provenance) is distinct from an inferred or predicted observation. A **shape** is relative to the capo; **sounded events** are absolute MIDI notes in played order, not necessarily all fretted strings. **Keep shapes** and **keep sounding** are separate capo intentions. #610 defines the proposed state contract; #993 is a draft consumer, not a shipped authority.
- **Cloud mandate** — an explicitly scoped GitHub issue. A **run** is an execution attempt in GitHub Actions, not proof of delivery. A **handoff** links the issue, branch/PR, exact SHA, tests, unresolved findings and next step. **Wayfinder** reconciles these durable records across sessions; it does not grant execution authority. **Retro** captures reusable lessons after a meaningful outcome.
- **Adversarial review** — independent challenge of a change's claims using counterexamples, deterministic oracles and evidence; a green workflow alone cannot establish correctness.
- **Mutation testing** — deliberately alter a program and measure which tests detect a behavioral difference. **Killed**, **survived**, **uncovered**, and **timeout** are distinct outcomes; a high score is not proof of correctness. Prioritize high-fan-in domain invariants and user-visible failures; avoid equivalent mutants and score gaming.
- **Quality lens** — read-only DuckDB analytics over versioned quality records; source JSON/Parquet and exact Git identities remain authoritative. **Fan-in** counts incoming dependency edges, not file coverage. **Provenance join** matches explicit source identifiers and commits; unmatched/different-ref records remain unknown or dated evidence, not a current causal correlation. GA #997 investigates this, not a production migration.
