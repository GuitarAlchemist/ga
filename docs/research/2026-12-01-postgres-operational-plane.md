---
id: 2026-12-01-postgres-operational-plane
date: 2026-12-01
status: active          # evidence collected; no independent model has re-checked the verdict yet
domain: code
question: Can one PostgreSQL replace the operational stores GA runs today (MongoDB, the JSON-file memory and transcript stores, the Redis cache, a durable job queue) instead of adding another database?
hypotheses:
  - claim: PostgreSQL can hold every operational record GA keeps today with stronger integrity and concurrency guarantees, at latencies that do not matter for GA's volumes.
    refuted_if: a store loses data or duplicates effects under concurrent writers, worker crashes or a database crash; or a current dependency has a requirement PostgreSQL cannot meet without a second system.
tools: [go, pgx, npgsql, docker, mongosh]
artifacts: Tools/pg-spike-ops/results/2026-12-01/
validators: []
confidence: medium
supersedes: null
superseded_by: null
---

# PostgreSQL as GA's single operational store: evidence from a prototype

**Date:** 2026-12-01
**Type:** research (not a commitment to build). MongoDB is untouched; no default registration changed.
**Question:** Can one PostgreSQL replace the operational stores GA runs today (MongoDB, JSON-file
memory and transcripts, Redis cache, a durable job queue) rather than add another database?
**Scope:** the operational plane only. Retrieval (the OPTK index, pgvector) and the analytical plane
(JSONL telemetry, DuckDB, ADR 0001/0007) are out of scope.

## TL;DR

**Partial yes.** In this prototype PostgreSQL held every operational record type GA has (chord
templates, voicings, tunings, ordered progressions, users, refresh tokens, tabs, chat transcripts, a
job queue, a disposable cache table). It did better than the current stores where they are weak: two
processes writing `~/.ga/transcripts.json` lost **50% of new turns in 10 of 10 runs**, PostgreSQL lost
none, and the job queue kept **0 duplicate and 0 lost effects in 30 of 30 runs**, including worker kills
and SIGKILLs of the database. Its constraints also rejected real defects that MongoDB stores silently:
**14,616 of 25,900 chord documents are duplicate copies** and **25 of 1,044 voicings** use the opposite
diagram string order. It does **not** replace the in-process L1 cache: HybridCache answers in about 2 µs,
PostgreSQL in about 350 µs. **Main caveat:** the PROD chat path runs with no database today. Moving the
JSON files into PostgreSQL adds a server that PROD must keep running, and the only measured live pain,
two processes sharing one transcript file, may have cheaper fixes (one file per process, SQLite, or
append-only JSONL). Those alternatives were not measured.

---

## 1. Question

ADR 0007 keeps MongoDB as the operational/document plane and never evaluated PostgreSQL (#595 has no
findings; #596 was closed unrun). Since then the Mongo vector-search stack and the document-processing
service were deleted, the live Mongo instance holds 25,900 chords, 1,044 voicings, 1 user, 21 refresh
tokens and 1 tab, and PROD GaApi runs without any database: its live state is the OPTK file, two JSON
files under `~/.ga/` and JSONL telemetry (inventory of 2026-12-01). The pain: GA maintains MongoDB, an
optional Redis, and hand-rolled JSON persistence for a small amount of state, and no one has measured
whether one engine would carry it. A decision on #590/#595 needs that evidence before anyone adds or
removes a database.

## 2. Hypothesis

- **Claim:** PostgreSQL can hold every operational record GA keeps, with stronger integrity and
  concurrency guarantees, at latencies that do not matter at GA's volumes.
- **Refuted if:** a PostgreSQL-backed store loses data or duplicates effects under concurrent writers,
  worker crashes or a database crash; or a current dependency needs something PostgreSQL cannot do
  without a second system.
- **Strongest counterargument (stated up front):** nothing in PROD needs a database today. A server
  process is an operational cost (backups, upgrades, a process that must be up) that a single-host,
  single-operator product may not want. The measured failures of the JSON store only occur when two
  processes share one file.
- **Prior art:** the queue design (`FOR UPDATE SKIP LOCKED`, leases, transactional effects) is the
  standard PostgreSQL job-queue pattern used by queue libraries built on PostgreSQL; this study tests
  it against GA's needs, it does not claim novelty. ADR 0007 rider 1 already requires ordered
  progression steps and tunings that keep duplicate strings "regardless of engine".

## 3. Method (reproducible)

Everything is in [`Tools/pg-spike-ops/`](../../Tools/pg-spike-ops/README.md); its README lists the
exact commands, versions and limits. Summary:

```powershell
docker run -d --name ga-pg-ops -p 127.0.0.1:55433:5432 --cpus 2 --memory 2g -v ga-pg-ops-data:/var/lib/postgresql `
  -e POSTGRES_PASSWORD=spike -e POSTGRES_USER=spike -e POSTGRES_DB=gaops pgvector/pgvector:0.8.6-pg18-trixie
# read-only mongoexport/mongosh export of ga-mongodb to a temp dir (private fields hashed; see README)
pg-spike-ops relational -export <dir> -config Common/GA.Business.Config -out <results>          # experiment 1
TranscriptBench parity|concurrency|crash --backend json|pg ...                                   # experiment 2
pg-spike-ops queue -scenario steady|worker-crash|db-restart -workers N -jobs M -runs 5 ...         # experiment 3
pg-spike-ops cache ... ; TranscriptBench cache-l1 ...                                              # experiment 4
```

- **Inputs:** read-only export of `ga-mongodb` (MongoDB 8.2.3) taken 2026-12-01;
  `Common/GA.Business.Config/Instruments.yaml` and `ChordProgressions.yaml` at this branch's commit.
- **Environment:** PostgreSQL 18.6 (`pgvector/pgvector:0.8.6-pg18-trixie`), default configuration,
  2 vCPU / 2 GB, Docker Desktop 29.2.1 on WSL2; Windows 11, Core Ultra 9 285K. Go 1.27.1 + pgx 5.13.0;
  .NET 10.0.115 + Npgsql 11.0.0. Clients reach the server through Docker Desktop's port forward
  (about 0.3 ms per round trip), which dominates client-side latency.
- **Seam (C#):** `ITranscriptTurnWriter`
  (`Common/GA.Business.ML/Agents/Memory/ITranscriptTurnWriter.cs`) is the write-only interface the chat
  runtime needs. `ChatTranscriptStore` implements it, `MemoryHook` now depends on it, and `GaPlugin`
  registers it with `TryAddSingleton`, forwarding to the same JSON store. The default is unchanged. The
  PostgreSQL implementation (`Tools/pg-spike-ops/TranscriptBench/PostgresChatTranscriptStore.cs`)
  stays in the spike tool and is not registered anywhere. The cross-session reader remains the separate
  `IOperatorTranscriptReader`, so the seam does not widen the chat runtime's access.

## 4. Evidence

Raw files: [`Tools/pg-spike-ops/results/2026-12-01/`](../../Tools/pg-spike-ops/results/2026-12-01/).

### 4.1 Relational model (experiment 1)

Schema: [`sql/relational.sql`](../../Tools/pg-spike-ops/sql/relational.sql). Tunings are ordered
`tuning_string` rows keyed by `(tuning_id, string_index)`; progressions have ordered steps keyed by
`(progression_id, position)` with a foreign key to a canonical `chord` (root + relative pitch-class set);
voicings carry a fret array checked against the tuning by a trigger (one fret per string, MIDI notes =
open note + capo + fret); users and refresh tokens have a foreign key, a unique token hash and expiry
checks.

| Table | Source | Read | Inserted | Rejected (rule) |
|---|---|---:|---:|---|
| instrument | Instruments.yaml | 122 | 122 | 0 |
| tuning | Instruments.yaml | 280 | 280 | 0 |
| tuning_string | Instruments.yaml | 2,041 | 2,039 | 2 (`tuning_string_midi_check`) |
| progression | ChordProgressions.yaml (incl. variations, transpose tables) | 81 | 81 | 0 |
| progression_step | ChordProgressions.yaml | 291 | 291 | 0 |
| chord_template | Mongo `guitar-alchemist.chords` | 25,900 | 8,628 | 17,272 (`chord_template_name_uq` 11,960; `chord_template_note_count` 5,312) |
| voicing | Mongo `guitaralchemist.voicings` | 1,044 | 1,019 | 25 (`voicing_midi_matches_frets`) |
| app_user / refresh_token / tab | Mongo | 1 / 21 / 1 | 1 / 21 / 1 | 0 |

Findings (each is a defect in the current data that the current store accepted):

1. **Every chord template is stored 2 to 4 times.** The 25,900 documents hold 11,284 distinct names; all
   copies of a name have identical pitch-class set, description and stacking type, and differ only by
   `Id` (for example "Ionian Degree5 Add11" has Ids 143, 5617, 13093 and 18567). The collection has no
   unique index (its 5 indexes are all non-unique), so repeated imports were accepted. Inferred cause:
   the importer ran several times. Only 11,284 rows are real.
2. **`NoteCount` does not mean "distinct pitch classes" for 5,312 documents.** Example: "Whole-tone
   Degree1 Seventh" has `NoteCount` 4, `PitchClassSet` [0,4,8], and an interval list containing a
   0-semitone entry. Stacked thirds on symmetric scales wrap onto the same pitch class; `PitchClassSet`
   deduplicates and `NoteCount` does not. A relational model has to choose a definition explicitly.
3. **25 of 1,044 voicings use the opposite diagram string order.** An independent audit of both
   orders: 1,015 voicings match their stored MIDI notes only when the diagram lists the highest string
   first, 25 only when it lists the lowest string first, 4 match either way, 0 neither. The trigger
   caught the 25.
4. **Two harp-guitar tunings use a group separator** (`E2 A2 D3 G3 B3 E4 | A1 G1 F1`) that a flat
   "list of notes" model cannot represent; it needs a string-group (course) column.
5. 137 of 280 tunings have duplicate open notes; the ordered child table keeps them, as ADR 0007
   rider 1 requires.
6. Auth hygiene: of the 21 refresh tokens, 1 is revoked, 20 expired without being revoked, and 0 are
   active (newest created 2026-05-09). Nothing deletes expired tokens; in PostgreSQL that is one
   scheduled `DELETE`.

Representative queries (server execution time, p50 of 20 runs; client p50 adds the ~0.3 ms round trip):

| Query | Rows | Server p50 (ms) | Client p50 (ms) |
|---|---:|---:|---:|
| templates containing {4,10} (GIN on `smallint[]`) | 1 | 0.164 | 0.489 |
| ordered steps of "ii-V-I" with chord roots | 3 | 0.042 | 0.345 |
| all m7→7 steps a fourth apart (self-join on position+1) | 1 | 0.056 | 0.356 |
| standard-tuning voicings, root C, min fret ≤ 5 | 20 | 0.048 | 0.336 |
| progression chords with a catalog template (array equality) | 1 | 0.374 | 0.672 |
| active refresh token by hash | 0 | 0.009 | 0.265 |
| recursive progression → variation tree | 2 | 0.064 | 0.324 |
| tunings with duplicate open notes | 137 | 0.678 | 0.852 |

79 of the 80 chord symbols used by progressions have a matching template; the exception is
`Bb7(#11)`. The array-equality query took 11.3 ms without a B-tree index on `pitch_class_set` and
0.37 ms with one; the GIN index only serves containment.
Sizes (`relational-sizes.csv`): `chord_template` 4.0 MB for 8,628 rows including two indexes; MongoDB
reports 2.3 MB storage + 2.8 MB indexes for 25,900 compressed documents. The two numbers do not compare
like for like (different row counts, compression and index sets).

### 4.2 Transcript store: JSON file vs PostgreSQL behind the seam (experiment 2)

Parity: the same scripted appends through both implementations give identical `GetRecentAsync`
output (all sessions and top 2), and both reject the roles `tool`, `function` and a prompt-injection
role (`transcript-parity.jsonl`).

Two writer processes appending to the same store at the same time, 5 runs each:

| Backend | Pre-existing data | New turns attempted | Acknowledged | Append errors | New turns persisted | Acked turns lost | Append p50 / p95 / p99 (ms) |
|---|---|---:|---|---|---|---|---|
| JSON | empty | 600 | 67–128 | 472–533 per run | **300 every run** | 25–33 | 2.0 / 12.9 / 29.8 |
| JSON | 16,000 turns, 8,138,697 bytes (production file: 8.1 MB) | 120 | 66–83 | 37–54 | **60 every run** | 32–40 | 34.1 / 51.2 / 100.8 |
| PostgreSQL | empty | 600 | 600 | 0 | 600 | 0 | 3.6 / 4.2 / 5.9 |
| PostgreSQL | 16,000 turns | 120 | 120 | 0 | 120 | 0 | 3.6 / 4.4 / 89.9 (first connection) |

Mechanism (read from the code, confirmed by the errors): each process loads the file once at
construction and rewrites the whole file from its own in-memory copy on every append, so the last
writer wins and the other process's turns disappear. Exactly one writer's turns survive in each run.
Both processes also use the same `transcripts.json.tmp` path, so appends fail with
`IOException: The process cannot access the file ... transcripts.json.tmp because it is being used by
another process` or `FileNotFoundException` for the `.tmp`. `MemoryStore` (`~/.ga/memory.json`) uses
the same load-once and rewrite-everything `Save()` (`MemoryStore.cs:832-846`), so the same failure applies
to it by construction. It was not measured.

Kill during writes (one writer, TerminateProcess at a random point, 16,000-turn seed, 5 runs):

| Backend | Acked turns lost | Store state after kill |
|---|---|---|
| JSON | 0 in 5/5 | file intact; `.tmp` left behind in 1/5 |
| PostgreSQL | 0 in 5/5 | 1 turn persisted but never acknowledged in 4/5 (commit landed, the ack was not printed) |

So the JSON store is crash-safe within one process (the atomic rename works). It fails when several
processes share the file. Whether PROD and DEV GaApi actually write the same file at the same time is
inferred from both running as the same Windows user, not observed.

### 4.3 Durable job queue (experiment 3)

Schema: [`sql/queue.sql`](../../Tools/pg-spike-ops/sql/queue.sql). Workers claim one job with
`FOR UPDATE SKIP LOCKED` across ready jobs and running jobs whose lease (2 s) expired. They write the
job's effect and mark it done in one transaction fenced on the attempt number. Failures are retried
with exponential backoff (20 ms base, cap 2 s, jitter) up to 5 attempts, then moved to the dead-letter
table. Enqueue uses `ON CONFLICT (queue, idempotency_key) DO NOTHING`. `pg_notify` is only a wake-up
hint: workers always poll every 500 ms. Each run's mix: about 2% poison jobs (always fail), 7% fail 1–2
times, and about 10% of jobs enqueued twice. Workers are separate processes. A second table records a
deliberately non-transactional side effect written before the completion transaction, to show what
at-least-once delivery means.

| Scenario (5 runs each) | Pass | Duplicate effects | Lost effects | Non-transactional duplicates | Throughput (jobs/s, median) | End-to-end p50 / p95 / p99 (ms, median of runs) |
|---|---|---|---|---|---:|---|
| steady, 4 workers, 5,000 jobs up front | 5/5 | 0 | 0 | 0 | 293 | queue-wait dominated |
| steady, 8 workers, 5,000 jobs up front | 5/5 | 0 | 0 | 0 | 541 | queue-wait dominated |
| paced 100 jobs/s, NOTIFY on | 5/5 | 0 | 0 | 0 | 91 | **10.4 / 50.7 / 113.9** |
| paced 100 jobs/s, NOTIFY off (poll only) | 5/5 | 0 | 0 | 0 | 90 | **182.2 / 489.3 / 686.8** |
| kill worker w0 at 30% done | 5/5 | 0 | 0 | 1 row total | 186 | — |
| SIGKILL the PostgreSQL container at 30% done, restart | 5/5 | 0 | 0 | 10 rows total | 209 | — |

"Pass" means: job rows = distinct keys (3,000 or 5,000 despite 3,296–5,512 enqueue calls), done and
dead counts equal the planned mix exactly, dead-letter rows = dead jobs, no job left non-terminal,
every done job has exactly one effect, and no effect exists for a job that is not done. Service time
(claim → commit, 1 ms of simulated work) is p50 7.6–8.4 ms, almost entirely client round trips. The
p95/p99 of the paced runs include the 7% of jobs that wait out a retry backoff. Throughput doubles from
4 to 8 workers, so the server was not the bottleneck. With NOTIFY disabled every job still completed,
only later, which is the "notification is a hint" property.

For comparison, the only durable queue in the codebase today, ScenesService's `MongoJobStore`, claims
with `FindOneAndUpdate` and has no lease or heartbeat. A job claimed when its worker crashes stays
`Running` forever (inventory §5, from reading the code).

### 4.4 Disposable cache (experiment 4)

Same workload for each store: 10,000 keys, Zipf(1.1) popularity, 90% reads with a write on miss, 10%
writes, 1 KiB values, 8 concurrent clients, 100,000 operations, 5 runs (medians).

| Store | ops/s | Get p50 / p99 (ms) | Set p50 / p99 (ms) | WAL per run |
|---|---:|---|---|---:|
| HybridCache L1 (in-process, as GaApi runs in PROD) | 1,831,153 | <0.001 / 0.004 | 0.002 / 0.010 | — |
| PostgreSQL UNLOGGED table | 20,189 | 0.354 / 0.636 | 0.365 / 0.636 | 0.66 MB |
| PostgreSQL logged table | 9,437 | 0.337 / 0.574 | 2.950 / 6.514 | 13.1 MB |

Truncation test (`cache-crash-test.jsonl`), 10,000 rows in each table after a `CHECKPOINT`:

| Step | Logged rows | UNLOGGED rows |
|---|---:|---:|
| after fill | 10,000 | 10,000 |
| after clean restart (SIGTERM) | 10,000 | 10,000 |
| after SIGKILL + crash recovery | 10,000 | **0** |

UNLOGGED tables are only acceptable for data that can be recomputed. Note that the cross-language
comparison (C# for HybridCache, Go for PostgreSQL) only supports the order-of-magnitude conclusion.
Redis was not measured: nothing runs it in dev or PROD today.

### 4.5 MongoDB replacement surface (experiment 5)

Counted on this branch with grep and line counts. "Live" means registered in a host that runs today.

| Mongo-backed code | Routes / consumers | Built by CI? | Live? | Mongo features used | Port effort |
|---|---|---|---|---|---|
| GaApi `UserService` + `TokenService` (103 + 141 lines) over `users`, `refresh_tokens` | `/api/auth/challenge/{provider}`, `/callback/{provider}`, `POST /refresh`, `POST /logout`, `GET /me` ([Authorize] on `/me` only); publicly routed to PROD via the tunnel's `/api/.*` rule | yes | registered; PROD has no JWT key, so sign-in is not configured | ObjectId keys, filters | **M**: two tables, unique token hash, partial index (prototyped here) |
| GaApi `MongoDbService` (396 lines) over `chords` (+ declared `chord-templates`, `scales`, `progressions`, `voicings` collections) | `MonadicChordsController` at **`/api/monadic/chords`** (9 GET routes: count, {id}, quality, extension, stacking, search, {id}/similar, statistics, qualities; no [Authorize]); GraphQL `MongoCollectionsQuery`; `HealthCheckService` chord count | yes | registered; Mongo client is lazy, and PROD sets no connection string | equality filters, array equality on `PitchClassSet`, case-insensitive regex search | **M**: SQL equivalents exist (array equality + B-tree, `ILIKE`/`pg_trgm`); deduplicate the data first (finding 1) |
| ScenesService `MongoJobStore`, `MongoCancelStore`, `MongoSceneStore` (GridFS) | hosted `SceneBuildWorker` | no (not in `AllProjects.slnx`) | DEV AppHost only; `scenes_db` empty | `FindOneAndUpdate` claim, GridFS blobs | **M** for the queue (prototype above); blobs need `bytea` or a file store, **M–L** |
| `GA.Data.MongoDB` (72 files, 5,746 lines): RAG services, GridFS `AssetService`, corpus repositories | GaCLI, GaChatbotCli; `AddRagServices` only through the uncalled `AddGuitarAlchemistFullStack` | yes | no live host | GridFS, vector collections (none exist in the live instance) | **L** to port; deletion candidate first |
| GA.MusicTheory.Service `MongoDbService` (511 lines) + `DatabaseController` | DEV only | yes | DEV AppHost | `$group` analytics | **M**; or delete with the dead microservices |
| `GA.{Analytics,BSP,Fretboard,Knowledge}.Service` copies (452–455 lines each) + `AssetRelationshipService` | none (AppHost lines commented out) | yes (all four in `AllProjects.slnx`) | no | copies of GaApi's service | **delete**, do not port (ADR 0007 already lists them) |
| `MongoRoutingFeedback` (183 lines) | `SemanticRouter` optional dependency, only via the uncalled full-stack helper | yes | no | inserts | **S** or delete |
| GaCLI (10 commands), `Tools/{MongoImporter, MongoVerify, EmbeddingGenerator, LocalEmbedding, GaDataCLI}` | offline tooling | partly | manual | import/indexing, Qdrant alongside | **M–L** in total, only if the data moves |

37 C# files outside `GA.Data.MongoDB` reference the Mongo driver; 13 project files reference
`MongoDB.Driver` directly, at 5 different versions (2.29.0, 2.30.0, 3.2.0, 3.2.1, 3.5.0).

A second read-only survey (a separate agent, spot-checked against the code) added these details:

- **GraphQL exposes both `chords` and `voicings`** through `MongoCollectionsQuery`, as `IQueryable`
  with HotChocolate paging, projection, filtering and sorting. Porting it means moving `VoicingEntity`
  (342 lines) into an EF Core `DbSet` and migrating its data: **M–L**. Two more routes depend on Mongo
  through a count: `GET /api/health/database` and `GET /api/monadic/health/database`.
- **The chord search route puts the user's query into a regex without escaping it.**
  `MongoDbService.SearchChordsAsync` builds `Filter.Regex(..., new(query, "i"))` from the raw query
  string (`Apps/ga-server/GaApi/Services/MongoDbService.cs`, around line 213). It is reachable
  anonymously at `/api/monadic/chords/search`. This needs fixing whatever the engine; in SQL it would
  become `ILIKE` with escaped input or `pg_trgm`.
- **Refresh-token rotation** validates the old token and then revokes it in a separate step. That
  is not atomic, so there may be a race (not tested). In PostgreSQL it can be a single
  `UPDATE ... WHERE revoked_at IS NULL RETURNING`.
- **Survey estimate for porting everything still live:** about 4–7 days. That covers GaApi auth,
  monadic chords, GraphQL and health, plus GA.MusicTheory.Service and ScenesService. Roughly 10,000
  lines of other Mongo code are dead or tooling and are candidates for deletion.
- Only one test needs a live Mongo: `MongoCollectionsGraphQLTests`, marked Integration. There is no
  Testcontainers setup.

### 4.6 Dependency inventory

| Current dependency | Replaced by PostgreSQL? | Evidence | Migration effort | Rollback plan |
|---|---|---|---|---|
| Mongo `chords` (25,900 docs = 11,284 real) + `/api/monadic/chords`, GraphQL, health | **yes** | §4.1 load + queries, 4 data defects surfaced | M (dedup + repository seam + 9 routes) | keep Mongo read-only; switch the repository implementation back by configuration |
| Mongo `users` / `refresh_tokens` (`/api/auth/*`) | **yes** | §4.1 (FK, unique hash, expiry checks) | M | same; tokens can be re-issued, so losing them costs one sign-in |
| Mongo `voicings` (1,044) / `tabs` (1) | **yes** | §4.1 (fret/MIDI trigger caught 25 rows) | S for data; GaCLI tooling M–L if ported | re-import from the export |
| ScenesService job queue (`scene_jobs`, Mongo) | **yes, and stronger** | §4.3, 30/30 runs, lease recovery that `MongoJobStore` lacks | M (+ GridFS payloads M–L) | the queue tables are additive; drain and fall back |
| GridFS / RAG collections (`GA.Data.MongoDB`) | **not evaluated** | none exist in the live instance; no live host wires them | L, or delete | n/a |
| `~/.ga/transcripts.json` (`ChatTranscriptStore`) | **yes** | §4.2: 0 lost vs 50% lost with 2 writers; parity on reads | S–M (seam done; production project, config, migration of the 8.1 MB file) | register the JSON store again (it stays the default); export rows to JSON |
| `~/.ga/memory.json` (`MemoryStore`) | **partial** | same persistence code as transcripts, so same lost-update class (not measured); its BM25 + cosine search would need `tsvector` + pgvector, not tested | M | same pattern as transcripts |
| Redis as HybridCache L2 (off in PROD) | **partial** | §4.4: UNLOGGED table works as a disposable L2 (20k ops/s) | S (an `IDistributedCache` over PostgreSQL) | remove the L2 registration; L1 keeps working |
| HybridCache L1 (in-process) | **no** | §4.4: ~2 µs vs ~350 µs | — | — |
| `ConversationHistoryStore` (in-memory, lost on restart) | **possible, not measured** | — | S–M | — |
| JSONL telemetry, query-embedding logs | **no (out of scope)** | analytical plane; ADR 0001/0007 give it to DuckDB | — | — |
| OPTK index file | **out of scope here** | retrieval plane, evaluated separately | — | — |
| Qdrant, FalkorDB/Graphiti | **nothing to replace** | not used by GaApi (inventory §2–3) | delete, not port | — |

## 5. Verdict

- **Answer:** partial yes. PostgreSQL can be GA's single operational store for relational records,
  auth, transcripts and memory, durable jobs, and a disposable L2 cache. In every concurrency and crash
  test of this prototype it did at least as well as the store it would replace, and on transcripts and
  jobs it did measurably better. It does not replace the in-process L1 cache. It is not needed for
  JSONL telemetry or the OPTK file. GridFS/RAG was not evaluated because no such data exists live.
- **Hypothesis status:** not refuted for the operational records tested. The refutation conditions
  (loss or duplication under concurrency or crashes) did not occur in PostgreSQL in 45 runs (30 queue runs, 10 two-writer transcript runs, 5 kill-during-write
  runs). They did occur in the current JSON store.
- **Confidence:** medium. The guarantees (transactions, `SKIP LOCKED`, UNLOGGED truncation) are well
  understood and reproduced here. But it was one host, a 2-vCPU container, default settings,
  process-level crashes only (no power-loss test), and GA's volumes are small, so performance was never
  under real pressure. The JSON store's concurrent-writer failure is proven in the lab; that it happens
  in production is inferred.
- **Independent validation:** none yet. Per the research protocol this study stays `active` until
  another model re-checks the verdict against the raw results.
- **What the evidence does not settle:** whether to adopt PostgreSQL. The study shows it can carry the
  load. It does not show this beats the counterarguments: (a) PROD runs database-free today, and a
  server adds backups, upgrades and an always-up process; (b) the transcript problem could also be
  solved by one file per process, SQLite, or append-only JSONL, none of which were measured; (c) most
  Mongo code is dead or tooling, so "retire Mongo" is largely deletion, whatever the target engine.
- **One-way-door check:** nothing here changes a schema, OPTIC-K dimension or public API. The only
  production-code change is the `ITranscriptTurnWriter` seam, a two-way door: the default registration
  is unchanged and the interface can be removed in one commit.

## 6. Next

- Feed #595 / #590: this is the "PostgreSQL evaluated independently" evidence for the operational plane;
  the retrieval plane is a separate study.
- Cheapest real fix, independent of engine: stop two processes from sharing `~/.ga/transcripts.json` and
  `memory.json` (separate paths per deployment), and give `MemoryFileWriter` a unique temp file name.
- Data hygiene, independent of engine: deduplicate the Mongo `chords` collection (11,284 real rows) and
  fix the 25 reversed voicing diagrams.
- Before any adoption decision: measure the simpler alternatives in (b) above with the same
  `TranscriptBench` harness; add a tuned/remote PostgreSQL run if the latency budget ever matters.
