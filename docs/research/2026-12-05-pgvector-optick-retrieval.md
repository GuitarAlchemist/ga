---
id: 2026-12-05-pgvector-optick-retrieval
date: 2026-12-05
status: concluded
domain: code
question: Can PostgreSQL + pgvector reproduce the OPTK file index's WeightedPartitionCosine retrieval exactly, and match or beat the file scan on latency and throughput?
hypotheses:
  - claim: WeightedPartitionCosine reduces to an inner product on the stored compact vectors, so a pgvector exact scan returns the C# ranking.
    refuted_if: any query's rank-by-rank score profile differs from the C# scan by more than float32 summation noise (1e-6).
  - claim: pgvector (exact or ANN) serves the 414,564-voicing index at least as fast as the C# scan under the same 4-CPU budget, with recall@10 >= 0.99.
    refuted_if: exact-scan p50 is slower than the C# scan, or an ANN index that is faster has recall@10 < 0.99 against the C# top-10.
tools: [pgvector 0.8.6, PostgreSQL 18.6, Go pgx v5.13.0, Tools/pg-spike, Tools/pg-spike/baseline-cs]
artifacts: state/research/pgvector-optick-retrieval/
validators: []
confidence: high
supersedes: null
superseded_by: null
---

# PostgreSQL + pgvector as the OPTIC-K retrieval engine: semantics, recall and speed against the OPTK file scan

**Date:** 2026-12-05
**Type:** research (not a commitment to build). Evidence only; no production change.
**Question:** Can PostgreSQL + pgvector reproduce the OPTK file index's
`WeightedPartitionCosine` retrieval exactly, and match or beat the file scan on latency and throughput?

## TL;DR

pgvector's inner product on the OPTK compact vectors **is** `WeightedPartitionCosine`
(max deviation 2.4e-7 from the C# scores), and an exact pgvector scan returns the C# ranking
on 100% of 1,008 queries up to float32 summation noise. Only the choice among exactly tied
rows differs: 1.4% of top-10 lists, 70% of 4,096-row pools. But under the same 4-CPU budget
the exact scan is **7.4x slower** than the file scan (p50 32.9 ms vs 4.4 ms, 26-30 vs 217-238 q/s).
HNSW is faster (1.7 ms) but its recall@10 against the C# top-10 is 0.77, 0.44 on chord-symbol
queries, because large groups of tied voicings make the result depend on a tie-break an ANN
index cannot honor. So for retrieval PostgreSQL would **duplicate** the OPTK file, not replace
it. Its one measured advantage is filter pushdown (chord-name filter in SQL: identical results,
0.67 ms, no 4,096-row pool cap). That comes from having a metadata index, not from PostgreSQL.
Caveat: one machine; PostgreSQL ran in Docker/WSL2 with a CFS quota while C# ran natively
with CPU affinity, so the absolute latencies are indicative and the ratios are the finding.

---

## 1. Question

Epic #595 asks whether PostgreSQL could become GA's operational database, with pgvector named
as one reason. In production the only retrieval GA runs on every voicing query is the OPTK
file scan: `OptickSearchStrategy` mmaps `state/voicings/optick.index` (414,564 voicings,
124-dim compact OPTIC-K vectors, 243 MB) and runs a parallel exact dot-product scan with a
deterministic `(score desc, row index asc)` tie-break. ADR 0001 keeps live ranking on
`EmbeddingSchema.WeightedPartitionCosine` and out of any second engine whose idea of
"similar" differs. Nobody had measured whether PostgreSQL would (a) rank the same way,
(b) be faster or slower, and (c) replace the file or only duplicate it. The answer decides
whether retrieval is an argument for or against a PostgreSQL plane, independent of the
canonical-data question #595 also asks.

Scope: retrieval only. Canonical documents, auth, telemetry and the Mongo question are out of
scope here.

## 2. Hypotheses

- **H1 (semantics).** The OPTK file already stores each similarity partition L2-normalized
  and scaled by sqrt(weight) (`EmbeddingSchema.ExtractCompact`, `EmbeddingSchema.cs:259-285`),
  so `dot(compact a, compact b) = WeightedPartitionCosine(a, b)`. pgvector's negative inner
  product `<#>` on those vectors should therefore reproduce the C# ranking.
  *Refuted if* a query's rank-by-rank score profile differs by more than 1e-6.
- **H2 (performance).** Under the same 4-CPU budget, pgvector serves the index at least as fast
  as the C# scan, and an ANN index that is faster keeps recall@10 >= 0.99.
  *Refuted if* the exact scan is slower than C#, or the faster ANN index misses 0.99.
- **Prior art.** ADR 0001 (DuckDB/IX lens-only; the ranking-parity concern), ADR 0007
  (persistence planes; PostgreSQL never evaluated), #592 (Gel, which runs on PostgreSQL),
  the inventory's open question 4 (exact mode, non-unit norms, deep pools). pgvector's own
  documentation on HNSW/IVFFlat iterative scans (0.8.x). No earlier GA measurement of the OPTK
  scan existed (inventory section 7).

## 3. Method (reproducible)

All commands, with exact arguments, are in [`Tools/pg-spike/README.md`](../../Tools/pg-spike/README.md).
Summary:

1. **Ground truth is the production code.** `Tools/pg-spike/baseline-cs` calls
   `OptickSearchStrategy.SearchInternal` (the scan), `ApplyFilters`, `ParseChordName`,
   `HybridSearchAsync` and `MusicalQueryEncoder` by reflection. No reimplementation is
   compared against itself.
2. **Data.** A byte-identical copy of `state/voicings/optick.index` (SHA-256 `0A01020C…D583`,
   written 2026-11-28; dim 124, count 414,564: guitar 397,933, bass 8,468, ukulele 8,163;
   schema hash `37CD8ECF`). A Go OPTK reader (`Tools/pg-spike/optk.go`) was checked against
   the C# reader on all 414,564 rows (float64 sum and sum of squares of every vector,
   instrument per row): 0 mismatches (`verify_reader.out`). The table is list-partitioned by instrument (mirrors the
   file's instrument ranges); `embedding vector(124)` holds the file's float32 values
   (2,000 rows read back: 0 differ bitwise). Metadata columns: diagram, MIDI notes, pitch-class
   set, `quality_inferred`, and `root_pc`/`quality`/`bass_pc` computed by the C#
   `ParseChordName`.
3. **Queries (1,008).** 300 real voicing vectors sampled from the file (seed 42: 200 guitar,
   50 bass, 50 ukulele) plus 204 chord symbols (12 roots x 17 qualities) encoded by the
   production `MusicalQueryEncoder` (the chatbot's query path for a parsed chord symbol).
   Each base query runs unfiltered and with an instrument filter. Truth: C# top-50 for all,
   C# top-4096 pools (the hybrid path's chord-name pool) and `HybridSearchAsync` results for
   the 408 chord queries.
4. **Modes.** exact (`enable_indexscan=off`, `enable_bitmapscan=off`; parallel seq scan with 4 workers, plans in `explain_exact.out`,
   `ORDER BY embedding <#> q, id`), HNSW (`vector_ip_ops`, m=16, ef_construction=64, one index per
   partition, `ef_search` 40/100/200/400, `hnsw.iterative_scan=strict_order`), IVFFlat
   (`lists` = rows/1000 per partition: 398/8/8, `probes` 10/20/40,
   `ivfflat.iterative_scan=relaxed_order`). ANN results are re-sorted client-side by
   (score desc, id asc). Only one ANN index exists at a time.
5. **Metrics.** recall@10/@50 (set overlap with the C# list), exact ordered agreement,
   set equality, "differs only by ties" (every missing or extra row scores within 1e-6 of the
   K-th true score), and **score-profile equality** (the i-th returned score equals the i-th
   true score within 1e-6 for every rank, i.e. the same ranking up to the choice among tied rows).
6. **Performance.** C#: the harness pins itself to 4 logical CPUs (affinity `0xF`) with
   `DOTNET_PROCESSOR_COUNT=4`, warms 50 queries, then runs 504 queries (every 2nd query) at
   1, 4 and 16 concurrent clients, 5 runs each, `Stopwatch` per call (scan + top-K metadata
   decode). PostgreSQL: container `--cpus 4 --memory 4g`, same queries, same concurrency and
   runs, pgx pool, each call returns id/instrument/diagram/score, latency from
   `QueryPerformanceCounter`. Separate run with k=4096 over 204 chord queries (the hybrid
   pool). Restart: `docker restart` x5, time to first accepted connection and first two
   queries; C#: new process x5, open + first two queries.
7. **Full text.** `simple`/`english`/`french` configurations with and without `unaccent`; GIN
   over `to_tsvector('simple', quality_inferred)`. Compared with GA's current exact-symbol
   match (`ParseChordName` root pitch class + normalized quality, plus the chord-tone subset
   check `ApplyFilters` runs). FR/EN terms were tested on a synthetic 204-row glossary
   because the OPTK metadata carries no prose (see Limitations).

- **Environment:** Intel Core Ultra 9 285K, Windows 11 Pro 10.0.26300, Docker Desktop (WSL2),
  image `pgvector/pgvector:0.8.6-pg18-trixie` (PostgreSQL 18.6, pgvector 0.8.6, unaccent 1.1),
  `shared_buffers=1GB`, `work_mem=64MB`, `max_parallel_workers_per_gather=4`, `jit=off`,
  Go 1.27.1, .NET SDK 10.0.115, main at `13175a1b`.

## 4. Evidence

Raw per-query and per-run files: `state/research/pgvector-optick-retrieval/`.

### 4.1 Semantics: does `<#>` compute WeightedPartitionCosine?

`equiv_summary.json`, `equiv_random_pairs.csv`, `equiv_truth_pairs.csv`:

| Check | Pairs | Max abs difference |
|---|---:|---:|
| float64 per-partition WeightedPartitionCosine vs pgvector `-(a <#> b)` (random query x random row) | 1,000 | 1.65e-7 |
| float64 WeightedPartitionCosine vs float64 dot of the compact vectors | 1,000 | 1.13e-7 |
| C# `TensorPrimitives.Dot` (float32) vs pgvector, every C# top-50 pair | 50,400 | 2.38e-7 (2 ulp at 1.0) |

35,789 of the 50,400 scores (71%) are bit-identical as float32; the rest differ by 1-2 ulp
because the two engines sum the 124 products in a different order. The reduction is exact in
real arithmetic (it is how the file is built); per-partition cosine is scale-invariant, so
computing it on the stored slices equals computing it on the raw vectors.
The raw 240-dim vectors are not in the file, so the raw-side check relies on that identity
plus the existing C# contract tests (`SchemaLayoutContractTests`, `CompactVectorNormTests`).

### 4.2 Ranking agreement with the C# scan

1,008 queries, ground truth = C# `SearchInternal` (`recall_summary.csv`, `recall_<mode>_<param>.csv`):

| Mode | recall@10 all | recall@10 voicing q. | recall@10 chord q. | recall@50 all | identical top-10 list | set differs only by ties @10 | score profile equal @10 | score profile equal @50 | single-client p50 ms |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| exact | 0.996 | 1.000 | 0.992 | 0.994 | 0.986 | 0.008 | **1.000** | **1.000** | 32.40 |
| HNSW ef 40 | 0.751 | 0.986 | 0.405 | 0.741 | 0.703 | 0.252 | 0.961 | 0.888 | 1.17 |
| HNSW ef 100 | 0.770 | 0.994 | 0.440 | 0.754 | 0.712 | 0.264 | 0.982 | 0.937 | 1.33 |
| HNSW ef 200 | 0.781 | 0.997 | 0.463 | 0.761 | 0.714 | 0.269 | 0.989 | 0.956 | 2.00 |
| HNSW ef 400 | 0.780 | 0.997 | 0.461 | 0.770 | 0.714 | 0.272 | 0.992 | 0.966 | 4.09 |
| IVFFlat probes 10 | 0.780 | 0.995 | 0.464 | 0.761 | 0.716 | 0.270 | 0.992 | 0.937 | 4.70 |
| IVFFlat probes 20 | 0.779 | 0.996 | 0.460 | 0.768 | 0.718 | 0.272 | 0.996 | 0.950 | 6.91 |
| IVFFlat probes 40 | 0.784 | 0.997 | 0.470 | 0.772 | 0.720 | 0.272 | 0.998 | 0.986 | 10.14 |

"set differs only by ties" counts queries whose top-10 set is not equal but whose every
missing/extra row is tied (±1e-6) with the 10th true score; "set equal" + "ties only" is 1.000
for the exact scan in every subset (unfiltered/instrument/voicing/chord/guitar/bass/ukulele,
`recall_summary.csv`). The latency column comes from the sequential recall run, not the benchmark.

Deep pool used by the chord-name hybrid path (408 chord queries, k = 4096, `pool4096_summary.csv`):

| Mode | Subset | recall@4096 | identical pool order | identical pool set | score profile equal | single-client p50 ms |
|---|---|---:|---:|---:|---:|---:|
| exact | all 408 | 0.9963 | 0.297 | 0.794 | **1.000** | 36.3 |
| exact | unfiltered 204 | 0.9949 | 0.451 | 0.828 | **1.000** | 38.3 |
| HNSW ef 100 | all | 0.9614 | 0.000 | 0.010 | 0.402 | 14.7 |
| HNSW ef 100 | unfiltered | 0.9448 | 0.000 | 0.000 | 0.108 | 16.4 |
| HNSW ef 400 | all | 0.9737 | 0.000 | 0.010 | 0.404 | 15.5 |
| IVFFlat probes 20 | all | 0.8919 | 0.000 | 0.010 | 0.333 | 10.1 |
| IVFFlat probes 40 | all | 0.9438 | 0.000 | 0.010 | 0.333 | 13.7 |
| IVFFlat probes 40 | unfiltered | 0.9157 | 0.000 | 0.000 | 0.000 | 16.0 |

Every mode returned the full 4,096 rows (iterative scans enabled). The exact pool's 20.6% of
non-identical sets all differ only by tied rows.

Reading the tables:

- **Exact scan = same ranking.** Score profile identical on 100% of queries at k = 10, 50 and
  4096. Every set difference is a swap among rows tied within 1e-6 of the K-th score. The C#
  tie-break is `index asc` on exactly equal float32 scores; pgvector's summation order moves
  some tied scores by 1 ulp, so the tie-break picks different rows (identical top-10 lists:
  98.6%; identical 4096 pools: 29.7%).
- **HNSW is not a drop-in.** On voicing queries it is near-exact (recall@10 0.99-1.00). On
  chord-symbol queries recall@10 is 0.41-0.46 at every `ef_search`, while the score profile is
  0.95-1.00: a chord query has empty MORPHOLOGY/CONTEXT partitions, so hundreds of voicings of
  the same pitch-class set tie at the top and the index returns an arbitrary subset of them.
  The C# result is defined by the tie-break among those rows, which an ANN index cannot honor.
  For the 4096 pool the HNSW profile matches on 40% of queries (11% unfiltered).

### 4.3 Hybrid: chord-name filter + vector order

The production hybrid path (`HybridSearchAsync`) takes a 4,096-row pool, keeps rows whose
inferred chord name parses to the requested root and quality and whose pitch classes are a
subset of the chord tones (`ApplyFilters`), then re-ranks by playability.
`hybrid_summary.json`, `hybrid_per_query.csv`, 408 chord queries, no ANN index:

| SQL variant | Same rows as C# filtered top-10 (mean overlap) | Identical list, same order | Rows satisfying the C# chord match | Overlap with final (playability-ranked) top-10 | p50 / p95 ms |
|---|---:|---:|---:|---:|---:|
| key pushdown (`root_pc`, `quality`, `pc_set <@ chord tones`) | **1.000** | **1.000** (408/408) | 1.000 | 0.567 | 0.67 / 2.24 |
| FTS filter (`to_tsvector('simple', quality_inferred) @@ plainto_tsquery(symbol)`) | 0.391 | 0.221 | 0.868 | 0.666 | 0.58 / 3.15 |

134 of the 408 chord queries have no matching voicing at all in C# and SQL alike (no row whose
inferred name parses to that root and quality with only chord tones; for example `C6`, `Cm6`,
`C9`); 12 have between 1 and 9.

- Pushing the same predicate into SQL (`root_pc = ? AND quality = ? AND pc_set <@ ?` +
  `ORDER BY embedding <#> q, id`) returns exactly the C# filtered top-10, in order, for all 408
  queries. It also removes the pool: no query starved here, but SQL filters the whole
  partition, so a chord whose matches rank below row 4,096 would still be found.
- Overlap with the final production top-10 is lower (0.57) because `VoicingPlayabilityRanking`
  reorders score-tied rows; that step is application code and would stay in C#.
- FTS as the filter is worse than the key: 87% of its rows satisfy the C# chord semantics and
  it shares 39% of the filtered top-10.

### 4.4 Full text on chord symbols and terms

`fts_tokenization.csv`, `fts_symbol_collisions.csv`, `fts_corpus_precision.csv`, `fts_glossary.csv`, `fts_summary.json`.

Tokenization (`simple` parser; same for `english`/`french`):

| Input | tsvector | Effect |
|---|---|---|
| `C#m7b5` | `'c' 'm7b5'` | `#` splits the root; the sharp is lost |
| `F#` / `F` | `'f'` / `'f'` | sharp and natural roots collide |
| `CM7` / `Cm7` | `'cm7'` / `'cm7'` | case folding merges major-7 and minor-7 |
| `C7(#9)`, `C7#9` | `'c7' '9'` | parentheses and `#` split; any `c7` + `9` matches |
| `Am7/G` | `'am7/g'` | slash kept inside the token: `Am7` does not match its inversions |
| `Cmaj7(shell)/B` | `'cmaj7' 'shell' '/b'` | parenthesized tags split, bass becomes `/b` |
| `C°7` | `'c' '7'` | degree sign dropped |

Corpus precision against the C# match, 204 symbols, `plainto_tsquery('simple', symbol)`
(`phraseto_tsquery` gives identical numbers):

| Metric | Value |
|---|---:|
| Symbols with any FTS hit | 176 / 204 |
| Micro precision | 0.727 |
| Micro recall | 0.481 |
| Macro recall | 0.323 |
| Symbols with zero hits | 28 (every `F#...` symbol, every `dim7` except C, every `sus4` except C/F) |

Examples: `C` precision 0.37 / recall 0.33 (token `c` matches any name containing a bare `c`);
`C7b9` precision 0.02; `Cmaj7` precision 1.00 / recall 0.54 (misses `Cmaj7/E`-style inversions).

FR/EN terms (synthetic glossary, 13 probes x 5 configurations; macro averages):

| Config | Macro precision | Macro recall |
|---|---:|---:|
| simple | 0.73 | 0.83 |
| english | 0.58 | 0.83 |
| french | 0.72 | 0.97 |
| simple + unaccent | 0.83 | 0.97 |
| french + unaccent | 0.72 | 0.97 |

Accents need `unaccent` or the `french` stemmer (`septieme`, `fa diese mineur` miss under
`simple`). `english` drops `do` as a stop word, so `accord de do majeur` matches all 36 major-like
rows. AND semantics ignore word structure: `fa dièse mineur` also matches F#m6/F#m7/F#m9.
`Bossa` and `drop 2` match nothing: the voicing index has no style or technique text to search.
The probe expectations are hand-written rules, so treat these numbers as tokenizer behavior,
not retrieval quality.

### 4.5 Performance (4-CPU budget on both sides)

k = 10, 504 queries per run, 5 runs per concurrency (`bench_*_k10.csv`, `bench_summary.csv`):

| Engine | Clients | p50 ms | p95 ms | p99 ms | Throughput q/s, mean [min..max of 5 runs] |
|---|---:|---:|---:|---:|---|
| C# OPTK scan | 1 | **4.43** | 5.77 | 7.03 | 217 [211..226] |
| C# OPTK scan | 4 | 12.19 | 37.50 | 55.38 | 238 [203..255] |
| C# OPTK scan | 16 | 49.79 | 140.26 | 216.42 | 221 [187..253] |
| PG exact | 1 | 32.91 | 49.96 | 57.50 | 26 [26..27] |
| PG exact | 4 | 98.13 | 257.34 | 290.76 | 30 [29..31] |
| PG exact | 16 | 590.94 | 705.98 | 983.30 | 30 [29..31] |
| PG HNSW ef 100 | 1 | 1.70 | 2.38 | 2.73 | 574 [540..587] |
| PG HNSW ef 100 | 4 | 1.44 | 1.99 | 2.45 | 2,676 [2,549..2,792] |
| PG HNSW ef 100 | 16 | 1.88 | 64.43 | 70.17 | 3,068 [2,573..4,061] |
| PG IVFFlat probes 20 | 1 | 8.00 | 11.63 | 13.15 | 123 [113..126] |
| PG IVFFlat probes 20 | 4 | 7.54 | 10.72 | 11.71 | 521 [510..534] |
| PG IVFFlat probes 20 | 16 | 10.70 | 86.29 | 89.62 | 475 [459..496] |

The PostgreSQL p95 at 16 clients is the CFS quota at work: during the IVFFlat runs the
container was throttled in 102 of 901 100-ms periods (99 s in total, `cpu_stat_after_ivfflat_bench.out`).
C# at 16 clients oversubscribes its 4 CPUs (each call already runs a 4-way `Parallel.For`).

k = 4096 (the chord-name hybrid pool), 204 chord queries per run (`bench_*_k4096.csv`, `bench_summary_k4096.csv`):

| Engine | Clients | p50 ms | p95 ms | p99 ms | Throughput q/s, mean [min..max] |
|---|---:|---:|---:|---:|---|
| C# OPTK scan | 1 | **11.72** | 18.06 | 20.29 | 80 [75..84] |
| C# OPTK scan | 4 | 34.56 | 65.52 | 78.57 | 106 [98..112] |
| C# OPTK scan | 16 | 108.04 | 337.31 | 441.64 | 96 [90..106] |
| PG exact | 1 | 37.26 | 53.21 | 56.68 | 24 [23..24] |
| PG exact | 4 | 111.46 | 266.50 | 289.16 | 27 [26..28] |
| PG exact | 16 | 607.36 | 801.45 | 1,001.93 | 27 [25..28] |
| PG HNSW ef 100 | 1 | 16.22 | 23.13 | 27.78 | 59 [57..62] |
| PG HNSW ef 100 | 4 | 14.22 | 19.31 | 24.83 | 266 [254..277] |
| PG HNSW ef 100 | 16 | 91.98 | 104.22 | 173.82 | 201 [183..209] |
| PG IVFFlat probes 20 | 1 | 10.48 | 11.85 | 12.93 | 95 [94..96] |
| PG IVFFlat probes 20 | 4 | 10.23 | 12.12 | 17.40 | 383 [343..395] |
| PG IVFFlat probes 20 | 16 | 82.14 | 115.41 | 170.05 | 249 [194..299] |

At k = 4096 the ANN indexes lose most of their advantage (iterative scans walk deep) and their
pools are not the C# pool (section 4.2).

Filtered hybrid query (SQL key pushdown, btree + exact order over the matches, single client,
sequential over 408 queries): p50 0.67 ms, p95 2.24 ms. The C# hybrid path pays the full
4096-row scan above (p50 11.72 ms) before filtering.

Ingestion, indexes and storage (`ingest.csv`, `sizes.csv`, `container_memory.csv`):

Sizes in MiB.

| Item | Value |
|---|---|
| OPTK file (243,205,144 bytes; vectors 196.1 MiB) | 231.9 MiB, written by `OptickIndexWriter`, mmapped read-only |
| PostgreSQL heap + primary keys after load | 283.2 MiB (guitar heap 259.5 MiB) |
| `COPY` of 414,564 rows from the Go reader / `ANALYZE` | 1.7 s / 0.6 s |
| btree (`root_pc`, `quality`) / GIN FTS on `quality_inferred` | 2.9 MiB, 0.1 s / 2.2 MiB, 0.1 s |
| HNSW (m 16, ef_construction 64, 3 parallel maintenance workers) | 220.5 MiB, 13.0 s; database 516.7 MiB with it |
| IVFFlat (lists 398/8/8) | 217.7 MiB, 3.8 s |
| Container memory (cgroup, includes page cache) | peak 1.60 GB across load + HNSW build; 1.05 GB peak across IVFFlat build and benchmarks; about 0.55-0.71 GB steady with `shared_buffers=1GB` |
| C# harness working set | 240-315 MB (mmap pages + runtime) |

Restart and cold start (`restart_pg.csv`, `cold_csharp.csv`):

| Engine | Ready (5 runs) | First query | Second query |
|---|---|---|---|
| PG, `docker restart`, exact | 0.58-0.66 s to first accepted connection | 25-55 ms | 23-25 ms |
| PG, `docker restart`, HNSW ef 100 | 0.60-0.64 s | 11.7-13.7 ms | 5.4-6.0 ms |
| C#, new process (prefetch on, production default) | open 14-49 ms (whole process about 0.26 s) | 69-84 ms | 26-32 ms |

Both are "process-cold, OS-cache-warm": the WSL2 VM's and Windows' page caches were not
dropped, so neither number is a true disk-cold start. The C# second query is still slower than
its steady 4.4 ms because of JIT tiering.

## 5. Verdict

- **H1 (semantics): confirmed, with one qualification.** `-(a <#> b)` on the stored compact
  vectors equals `WeightedPartitionCosine` to within 2 ulp, and the exact scan reproduces the
  C# ranking (score profile equal on every query at k = 10, 50, 4096). It is not
  bit-identical: when float32 scores are exactly tied in C#, pgvector's different summation
  order can move one of them by 1 ulp, so the `index asc` tie-break picks other rows (1.4% of
  top-10 lists, 70.3% of 4,096 pools). ADR 0001's objection to IX ("a different similarity")
  does not apply to pgvector; the remaining parity gap is tie order.
- **H2 (performance): refuted.** Under 4 CPUs the exact scan is 7.4x slower at p50 with about
  1/8 of the file scan's throughput at k = 10. At k = 4096 it is 3.2x slower with about 1/3.5
  of the throughput. HNSW (ef 100) is 2.6x faster single-client at k = 10 with 11-14x the
  throughput, but it is slower than C# at k = 4096 for a single client (16.2 ms vs 11.7 ms).
  IVFFlat falls in between. No ANN
  setting reaches recall@10 0.99 overall (best 0.78). On voicing-vector queries they reach
  0.99-1.00. On chord-symbol queries they stay at 0.41-0.47 whatever `ef_search`/`probes` is,
  because the answer is a tie group that the index samples arbitrarily (score profile 0.95-1.00).
  For the 4,096 pool the ANN pools match the C# score profile on at most 40% of queries.
- **Replace or duplicate? Duplicate.** The OPTK file stays the build artifact
  (`OptickIndexWriter`), PostgreSQL would be loaded from it, and the only PostgreSQL mode that
  preserves the ranking is slower than the file. Replacing the file would mean accepting
  either a ranking change (ANN tie semantics, which needs sign-off and a chatbot-QA pass) or a
  7x slower scan.
- **Where PostgreSQL helped:** pushing the chord-name filter into SQL returned the C# filtered
  top-10 exactly (408/408), in 0.67 ms, without the 4,096-row pool cap. That is a property of a
  metadata index, which the OPTK path could also have in memory. Full-text search is not a fit
  for chord symbols: the parser splits `#`, folds `M`/`m`, keeps `/bass` inside tokens
  (micro recall 0.48 against the C# match). The voicing data has no FR/EN prose to search.
- **Confidence: high** for semantics and recall: computed against the production code on
  1,008 queries, every raw file committed. **Medium** for absolute latency: one machine,
  Docker/WSL2 against native, different CPU-limit mechanisms (see Limitations). The 7x and 8x
  ratios are far larger than those effects.
- **Independent validation:** none yet.
- **Belief recorded:** none.
- **One-way-door check:** nothing is proposed. Moving live retrieval to an ANN index would be
  a ranking change for OPTIC-K retrieval and needs explicit sign-off; this study does not
  justify one.

## 6. Limitations

- **Resource limits are comparable, not equal.** PostgreSQL: `--cpus 4` (CFS quota over
  all cores, inside the Docker Desktop WSL2 VM), `--memory 4g`. C#: affinity to logical CPUs
  0-3 plus `DOTNET_PROCESSOR_COUNT=4`. Which of the 285K's P/E cores those are was not checked.
  The C# process had no memory cap. PostgreSQL also pays loopback TCP through Docker's port
  forward on every call; that cost was not isolated.
- **Not disk-cold.** Restart and cold-start numbers keep the OS page caches (Windows and the
  WSL2 VM); dropping them needs privileges that were not used.
- **Interrupted run.** The machine slept during the first PostgreSQL exact benchmark
  (System log events 42/107 at 2026-12-05 12:59). That run was discarded and rerun after the
  Go binary started requesting `ES_SYSTEM_REQUIRED`; no sleep event falls inside any reported run.
- **Clock.** The first Go latencies were quantized to about 0.5 ms (Go's monotonic clock on
  Windows); every latency reported here comes from reruns timed with `QueryPerformanceCounter`.
- **Query realism.** Chord queries are the bare symbol through `MusicalQueryEncoder`; the
  chatbot's extractor may add tags or a mode, and no production query log was replayed (the
  logged query embeddings are bge text vectors, not OPTIC-K queries).
- **ANN tuning.** Only pgvector defaults (m 16, ef_construction 64) and lists = rows/1000.
  `halfvec` and quantization were not tried. Better tuning can raise voicing-query recall; it
  cannot make an ANN index return the lowest-index members of a tie group.
- **Not reproduced in SQL.** `VoicingPlayabilityRanking` and the comfort filter stay in C#.
  The raw 240-dim vectors are not in the file, so the raw-side identity rests on the
  scale-invariance argument plus the existing C# contract tests.
- **Glossary.** The FR/EN probe set is synthetic and its expectations are hand-written rules.
- **Out of scope.** Writes, incremental updates, re-index cost, backups, and `FindSimilarVoicingsAsync`
  (which a table keyed by id would make trivial).

## 7. Next

- **Smallest next experiment (engine-independent):** give the OPTK reader an in-memory
  posting list from (`root_pc`, `quality`) to row ids, built once from the metadata, and run the
  chord-name hybrid path as "score only the matching rows". Compare it with the 4,096 pool on
  the same 408 chord queries (identical filtered top-10 expected, latency well under the 11.7 ms
  pool scan). If it holds, the one retrieval advantage PostgreSQL showed is available without a
  database.
- For #595: retrieval is not an argument for a PostgreSQL plane. Any PostgreSQL decision should
  rest on the canonical-data and operational questions, with the OPTK file kept as the
  retrieval engine. pgvector would then only make sense as a convenience copy for ad-hoc SQL
  analysis, and DuckDB already fills that role (ADR 0001).
- If ANN serving is ever wanted, the blocker to address first is the tie-break, not the
  engine: decide whether results inside a tie group may change (and gate that with the
  chatbot-QA corpus) before benchmarking any ANN index again.
