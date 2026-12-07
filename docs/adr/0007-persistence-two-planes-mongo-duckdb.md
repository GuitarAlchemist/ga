# Persistence is two planes: MongoDB operational, DuckDB/Parquet analytical

**Status:** Accepted 2026-07-24 (owner). Decision issue: #594; epic: #590.
**Evidence:** spikes #591 (MongoDB inventory), #592 (Gel prototype, executed live),
#593 (DuckDB/Parquet on real datasets), #597 (MotherDuck desk eval + local compat).
Every claim below traces to a comment on one of those issues.

GA runs on a single live datastore (MongoDB, ~24 projects) whose coupling is
high and broad but shallow in kind: no transactions, no change streams, vector
search already strategy-pluggable — yet no repository seam, with
`IMongoCollection<T>`/`BsonDocument` leaking above the service boundary, and
the canonical music graph held together by embedded copies
(`ChordDocument.RelatedScales`) and name-string pointers
(`ProgressionDocument.Chords`, `ScaleDocument.Modes`) that silently orphan on
rename. Meanwhile DuckDB was already adopted de facto — three in-process
DuckDB.NET tools (GaDuckLens, QualityLens, GaDomainInvariants), production
Parquet (OPTICK SAE), and the ix `ix-duck` crates — just never named as a
decision. This ADR names it.

## Decision

**Two planes, one boundary:**

- **MongoDB keeps the operational/document plane:** canonical music documents
  (until the graph engine question reopens — see rider 1), RAG/vector
  collections (search stays behind `IVectorSearchStrategy`), GridFS blobs
  (assets, scenes), document processing, auth, telemetry.
- **DuckDB + Parquet owns the analytical/generated plane:** voicing and
  fretboard enumeration (667k rows), OPTICK SAE outputs (297k×1025, ~0.1%
  dense), set-class analytics, date-partitioned embedding logs, ML feature
  matrices, and the `$group` analytics reads currently aggregating in Mongo.
  Measured on real repo data (#593): 23.5× storage (zstd Parquet), ~28× scan
  vs raw JSONL, ~150× projection pushdown on the wide SAE matrix.
- **`chords` splits along the #591 seam:** the identity facet (Name/Root/
  Quality + relations) is canonical-graph data; the 427k generated enumeration
  rows and embeddings belong to the analytical plane.

**Rider 1 — Gel is the reference model, not a runtime.** The #592 prototype
proved the model right on live queries: identity-keyed typed links survive a
scale rename that Mongo's embedded copies and name strings silently orphan.
But the only .NET driver is community EdgeDB.Net 1.4.0 (May 2024, EdgeDB-5-era,
net6) against a Gel-7 server and GA's net10 — a live protocol-skew risk — and
Windows server DX requires WSL/Docker. The SDL schema from #592 is therefore
adopted as the *normative target model* for the canonical graph (including the
junction-type decision: ordered/repeating sequences like a 12-bar blues need a
`ProgressionStep`, and `Tuning.open_notes` must not collapse duplicate
strings — required regardless of engine). Re-evaluate the Gel *engine* when an
official Gel.Net driver ships or the community driver targets Gel 7+/net10.

**Rider 2 — MotherDuck is the pre-qualified, gated growth path; Databricks is
ruled out as the default.** Because MotherDuck *is* DuckDB, migration later is
a connection-string + `ATTACH` change on the same ADO.NET provider (hours);
Databricks is a re-platform (new dialect, UDFs don't port, Parquet→Delta+Unity,
loses the in-process model). Adoption triggers, verbatim from #597: (1) ≥2
concurrent live readers or a web app needing live query on shared state;
(2) a second machine or CI live-querying >~5 GB of shared analytics state
weekly or more (today's largest candidate is 59.5 MB); (3) governed external
collaborators. Until a trigger fires, shared datasets publish as Parquet on
object storage — which serves the no-vendor baseline today (proven locally via
`httpfs`) and becomes MotherDuck's input unchanged if one does. Storage never
forks.

## Consequences / immediate actions

1. Pin `DuckDB.NET.Data.Full` **1.5.3** ecosystem-wide (tools currently pin
   1.3.0). One bump resolves #593's version-drift risk and satisfies
   MotherDuck's ≥1.4.0 floor (#597).
2. Standardize the already-shipping patterns: persisted `.duckdb` built by
   `build-views.sql`, readers open `ACCESS_MODE=READ_ONLY`, zstd Parquet at
   rest, single-writer regenerate-and-swap only (DuckDB is single-writer).
3. Analytical datasets are **derived, regenerable, never source of truth** —
   they are rebuilt from generators, not migrated or backed up as canonical
   state.
4. Before any canonical-graph store change (including eventual Gel): introduce
   a repository seam. #591 ranks the migration surface; the `BsonDocument`-in-
   controller sites and the missing `IRepository<T>` boundary are the
   prerequisite work, not the engine swap itself.
5. The four dead microservice Mongo copies (Knowledge/Fretboard/Analytics/BSP,
   unwired in `AllProjects.AppHost`) are deletion candidates, not migration
   targets.

## Standing constraints (LOLLI)

Do not architect around Markov/Monte-Carlo outputs or experiment/benchmark
datasets — zero real data exists on disk (#593). Web-facing concurrent
analytics does not exist — it is a MotherDuck trigger, not a requirement.
Rejected options for the record: Mongo-as-is (keeps both proven weaknesses),
Gel-in-production-now (driver blocker), retiring Mongo (GridFS/RAG/auth have
no better home), Databricks-by-default (re-platform without a driving
workload).

## Amendment 2026-12-05: PostgreSQL evaluated (#595, #596) — NO-GO now, pre-qualified with triggers

**Status:** Accepted 2026-12-06 (owner sign-off on #981). The 2026-07-24
decision above stands, extended by this amendment.

**Question.** Should one PostgreSQL (with pgvector) replace MongoDB, the JSON
memory/transcript files, the Redis cache and the job-queue patterns as the
operational plane, while keeping DuckDB/Parquet, the IX UDFs and OPTIC-K's
`WeightedPartitionCosine` semantics?

**Evidence** (local spikes, no production change; reproduction commands and
raw results ship with the draft PRs):

| Area | Measured | Reading |
|---|---|---|
| Production reality | Public GaApi (:5262) runs with no database: state is JSON files and JSONL telemetry. Over 15 days of logs, the only Mongo-backed routes reachable are `/api/auth/*` (OAuth not configured in prod) and `/api/monadic/chords/*` (9 GETs). | There is no live operational-plane pain from Mongo itself. |
| Mongo surface | Live to port: auth, monadic chords, GraphQL chords/voicings, health, `GA.MusicTheory.Service`, ScenesService (GridFS + job claim) ≈ 4–7 days. About 10k LOC of other Mongo code is dead (RAG/asset/corpus services never registered, microservice copies, `MongoRoutingFeedback`, LmStudio). | Rider "retiring Mongo (GridFS/RAG/auth have no better home)" is weaker than in July: RAG is dead code, auth is unconfigured, GridFS serves one service. |
| Relational model (real export + YAML) | Every record type fits with FKs, ordered progression steps and per-string tunings. Constraints rejected 14,616 duplicate chord documents (25,900 docs, 11,284 distinct templates), 5,312 docs whose `NoteCount` ≠ \|PitchClassSet\|, 25 of 1,044 voicings with a reversed diagram string order. Queries 0.01–0.7 ms. | The data-quality defects are real and independent of the engine. |
| OPTIC-K vectors (414,564 voicings, 124-dim; #983) | pgvector inner product on pre-weighted vectors equals `WeightedPartitionCosine` within 2.4e-7; exact scan recall@10 = 0.996, every difference a tie (score profiles identical on 100% of queries). With 4 CPUs each, k=10: C# OPTK scan p50 4.4 ms, ~220 q/s; pgvector exact p50 32.9 ms, ~30 q/s; HNSW p50 1.7 ms but recall@10 0.77 (chord-symbol queries 0.44: answers sit in large tie groups an ANN index cannot order). Storage 283 MiB heap + 220 MiB HNSW vs the 232 MiB file. The chord-name filter in SQL reproduces the C# filtered top-10 exactly (408/408). | Exact search keeps the semantics but is ~7× slower than the scan production already runs; the fast index loses a quarter of the top 10. PostgreSQL would duplicate the OPTK file for retrieval, not replace it. |
| Full-text search | Chord symbols tokenize badly: `plainto_tsquery` micro recall 0.48, precision 0.73 over 204 symbols. Structured key pushdown (instrument/chord columns) reproduces the C# filtered top-10 exactly. | FTS is not a symbol search; filters must be structured columns. |
| Transcripts (new `ITranscriptTurnWriter` seam) | Two writer processes on the JSON store: 50% of turns lost in 10/10 runs and 31–89% of appends threw; PostgreSQL lost 0. Append p50 at 8.1 MB: JSON 34 ms, PostgreSQL 3.6 ms. Single-writer kill: no acknowledged turn lost in either. | The one live risk, but cheaper fixes (one file per process, append-only JSONL, SQLite) were not measured. |
| Durable jobs (SKIP LOCKED, leases, retries, idempotency keys, dead letter, NOTIFY as wake-up only) | 30/30 runs: 0 duplicate and 0 lost effects, including worker kills and SIGKILL of the database. 293 jobs/s with 4 workers, 541 with 8. At 100 jobs/s, p50/p95/p99 10/51/114 ms with NOTIFY vs 182/489/687 ms polling. | The pattern is sound; GA has no durable-job workload in production today. |
| Cache | HybridCache L1 1.8 M ops/s. UNLOGGED table 20 k ops/s with 20× less WAL than logged, and emptied by crash recovery (10,000 → 0 rows). | PostgreSQL can only be a disposable L2; no current need. |

**Verdict: NO-GO for a production migration now.** The measurements remove
no live pain: production runs without a database, OPTIC-K retrieval would get
slower, and the only measured failure (concurrent transcript writers) has
cheaper candidate fixes. **GO as the pre-qualified operational engine**: if
the operational plane has to change, PostgreSQL is the target, not a
Mongo upgrade.

**Revisit triggers** (any one reopens this amendment):

1. A second process must write the same memory/transcript state, and the
   cheaper fixes fail a two-writer test like the one above.
2. A durable job workload appears (ScenesService in production, scheduled
   evaluation runs, ingestion), needing at-least-once delivery with
   idempotent effects.
3. The owner decides to retire MongoDB (for example to stop running
   `ga-mongodb` beside the stack), or auth goes live in production; port the
   live surface above, delete the dead code, keep GridFS content in object
   storage or `bytea`. PostgreSQL then replaces MongoDB outright, never runs
   beside it as a third persistence mechanism.
4. Vector search needs filtering or joins that the OPTK file scan cannot
   express, and a measured pgvector index (HNSW) keeps recall@10 ≥ 0.99
   within the latency budget.

**Actions that hold regardless of the engine:**

- Deduplicate the `chords` collection and fix the `NoteCount` and
  reversed-diagram defects at their generators.
- Delete the dead Mongo code (consequence 5 extended to the RAG/asset
  services, `MongoRoutingFeedback` and LmStudio).
- Keep the `ITranscriptTurnWriter` seam (consequence 4) and fix the
  two-writer transcript loss with the cheapest option that passes the
  two-writer test. First candidates: separate state directories for the
  production and development hosts, which today share the same home-directory
  files, and a unique temporary file name per write.
- Treat chord search input as text, not a regex: the anonymous
  `/api/monadic/chords/search` route built a MongoDB regex from raw input
  (fixed in #982).
- ScenesService's Mongo job claim has no lease recovery: a job claimed by a
  crashed worker stays claimed. Add a lease before it runs in production,
  whatever the store.

**Assumptions and falsifier.** Assumes traffic stays single-host and
single-writer per store. The NO-GO is wrong if a cheap transcript fix still
loses turns under two writers, or if a production feature needs durable jobs
before the next review.
**Strongest counterargument:** one PostgreSQL would retire three systems
(Mongo, Redis, JSON files) and enforce the constraints that exposed the data
defects. **Answer:** none of those systems is causing user-visible failure
today, and adding a production database service is a one-way operational
commitment; the constraints can be applied to the generators first.
**Reversibility:** this amendment changes nothing in production; the spikes
are research-only and the transcript seam is behaviour-neutral.
