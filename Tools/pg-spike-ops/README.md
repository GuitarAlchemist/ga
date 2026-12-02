# pg-spike-ops: PostgreSQL operational-plane prototype

Throwaway spike for the question "can one PostgreSQL replace the operational
stores GA runs today (MongoDB, JSON-file memory and transcripts, the Redis
cache, a durable job queue) instead of adding another database?". Nothing in
production references this directory. The write-up and verdict are in
[`docs/research/2026-12-01-postgres-operational-plane.md`](../../docs/research/2026-12-01-postgres-operational-plane.md).

| Part | What | Language |
|---|---|---|
| `relational.go`, `sql/relational.sql` | Experiment 1: relational model, load of the real Mongo export + YAML, constraint findings, representative queries | Go (pgx) |
| `TranscriptBench/` | Experiment 2: JSON `ChatTranscriptStore` vs `PostgresChatTranscriptStore` behind the `ITranscriptTurnWriter` seam; HybridCache L1 half of experiment 4 | C# (must drive the real C# store) |
| `queue.go`, `sql/queue.sql` | Experiment 3: durable job queue (`FOR UPDATE SKIP LOCKED`, leases, retries, idempotency keys, dead letter, LISTEN/NOTIFY as a hint) | Go (pgx) |
| `cache.go` | Experiment 4: logged vs UNLOGGED cache tables, crash truncation | Go (pgx) |
| `results/2026-12-01/` | Raw results of the runs reported in the write-up | JSONL / CSV |

## Environment used for the reported runs

- Host: Windows 11 Pro, Intel Core Ultra 9 285K, 63.7 GB RAM; Docker Desktop 29.2.1 (WSL2 kernel 6.18.58.1).
- PostgreSQL 18.6 from `pgvector/pgvector:0.8.6-pg18-trixie`, container `ga-pg-ops`, `--cpus 2 --memory 2g`,
  bound to `127.0.0.1:55433`, default configuration (`shared_buffers=128MB`, `fsync=on`, `synchronous_commit=on`).
- Go 1.27.1, `github.com/jackc/pgx/v5` v5.13.0. .NET SDK 10.0.115, Npgsql 11.0.0, Microsoft.Extensions.Caching.Hybrid 10.3.0.
- Source data: read-only export of the `ga-mongodb` container (MongoDB 8.2.3) on 2026-12-01, and
  `Common/GA.Business.Config/{Instruments,ChordProgressions}.yaml` at the commit of this branch.

Every client talks to PostgreSQL through Docker Desktop's localhost port forward; that round trip
(about 0.3 ms) dominates the client-side latencies. Server-side execution times are reported separately
where it matters. On this host Go's `time.Now()` only advances in ~0.5 ms steps (measured minimum
non-zero delta: 493 µs), so the Go tools time individual operations with `QueryPerformanceCounter`
(`hrtime_windows.go`); queue latencies come from the database clock (`clock_timestamp()`).

## Reproduce

```powershell
# 0. A dedicated PostgreSQL (never reuse another agent's container).
docker network create ga-pg-ops-net
docker run -d --name ga-pg-ops --network ga-pg-ops-net -p 127.0.0.1:55433:5432 --cpus 2 --memory 2g `
  -v ga-pg-ops-data:/var/lib/postgresql -e POSTGRES_PASSWORD=spike -e POSTGRES_USER=spike -e POSTGRES_DB=gaops `
  pgvector/pgvector:0.8.6-pg18-trixie

# 1. Read-only Mongo export (private data stays outside the repo; emails, provider ids and
#    token hashes are replaced by truncated SHA-256 digests).
$x = "$env:TEMP\pg-ops\mongo-export"; New-Item -ItemType Directory -Force $x
docker exec ga-mongodb mongoexport --quiet --db guitar-alchemist --collection chords --out /tmp/chords.jsonl
docker exec ga-mongodb mongoexport --quiet --db guitaralchemist --collection voicings `
  --fields id,diagram,chordName,midiNotes,pitchClasses,tuning,capoPosition,rootPitchClass,minFret,maxFret,forteCode,primeFormId,difficultyScore,voicingType,stringSet,cagedShape `
  --out /tmp/voicings.jsonl
docker cp ga-mongodb:/tmp/chords.jsonl "$x\chords.jsonl"; docker cp ga-mongodb:/tmp/voicings.jsonl "$x\voicings.jsonl"
docker exec ga-mongodb rm -f /tmp/chords.jsonl /tmp/voicings.jsonl
#    users.jsonl, refresh_tokens.jsonl and tabs.jsonl: see "Export of private collections" below.

# 2. Build the Go tool outside the repo.
cd Tools/pg-spike-ops; go vet ./...; go build -o $env:TEMP\pg-ops\pg-spike-ops.exe .
$exe = "$env:TEMP\pg-ops\pg-spike-ops.exe"; $o = "results\$(Get-Date -Format yyyy-MM-dd)"

# 3. Experiment 1 (about 90 s: row-by-row inserts so every rejected row is captured).
& $exe relational -export $x -config ..\..\Common\GA.Business.Config -out $o

# 4. Experiment 3 (each line = 5 runs; db-restart SIGKILLs and restarts ga-pg-ops).
& $exe queue -scenario steady -label throughput-w4 -workers 4 -jobs 5000 -runs 5 -out $o
& $exe queue -scenario steady -label throughput-w8 -workers 8 -jobs 5000 -runs 5 -out $o
& $exe queue -scenario steady -label latency-notify -workers 4 -jobs 3000 -rate 100 -runs 5 -out $o
& $exe queue -scenario steady -label latency-poll-only -notify=false -workers 4 -jobs 3000 -rate 100 -runs 5 -out $o
& $exe queue -scenario worker-crash -workers 4 -jobs 3000 -work-ms 5 -runs 5 -out $o
& $exe queue -scenario db-restart -workers 4 -jobs 3000 -work-ms 5 -runs 5 -out $o

# 5. Experiment 4, PostgreSQL half (ends with a clean restart and a SIGKILL of ga-pg-ops).
& $exe cache -keys 10000 -ops 100000 -runs 5 -out $o

# 6. Experiment 2 + HybridCache half of experiment 4 (C#).
dotnet build TranscriptBench -c Release
$tb = "TranscriptBench\bin\Release\net10.0\TranscriptBench.exe"; $p = "$env:TEMP\pg-ops\transcripts.json"
& $tb parity --path $p --out $o
& $tb concurrency --backend json --path $p --writers 2 --turns 300 --runs 5 --out $o
& $tb concurrency --backend pg --writers 2 --turns 300 --runs 5 --out $o
& $tb concurrency --backend json --path $p --writers 2 --turns 60 --seed-turns 16000 --runs 5 --out $o
& $tb concurrency --backend pg --writers 2 --turns 60 --seed-turns 16000 --runs 5 --out $o
& $tb crash --backend json --path $p --seed-turns 16000 --kill-after-acks 10 --runs 5 --out $o
& $tb crash --backend pg --seed-turns 16000 --kill-after-acks 10 --runs 5 --out $o
& $tb cache-l1 --keys 10000 --ops 100000 --runs 5 --out $o

# 7. Stop the container; keep its volume.
docker stop ga-pg-ops
```

### Export of private collections

`users`, `refresh_tokens` and `tabs` are exported with `mongosh` so that no personal value or secret
leaves the container: e-mail, provider user id and token hash are replaced by the first 16 hex digits of
their SHA-256 (enough to keep uniqueness checks meaningful), and tab content by its length.

```powershell
docker exec ga-mongodb mongosh --quiet --eval 'const c=require("crypto"); const h=s=> s==null?null:c.createHash("sha256").update(String(s)).digest("hex").slice(0,16); db.getSiblingDB("guitar-alchemist").users.find().forEach(u=>print(EJSON.stringify({_id:u._id, email_h:h(u.email), provider:u.provider, providerUserId_h:h(u.providerUserId), roles:u.roles, createdAt:u.createdAt, lastLoginAt:u.lastLoginAt})))' > "$x\users.jsonl"
docker exec ga-mongodb mongosh --quiet --eval 'const c=require("crypto"); const h=s=> s==null?null:c.createHash("sha256").update(String(s)).digest("hex").slice(0,16); db.getSiblingDB("guitar-alchemist").refresh_tokens.find().forEach(t=>print(EJSON.stringify({_id:t._id, userId:t.userId, tokenHash_h:h(t.tokenHash), expiresAt:t.expiresAt, createdAt:t.createdAt, revokedAt:t.revokedAt})))' > "$x\refresh_tokens.jsonl"
docker exec ga-mongodb mongosh --quiet --eval 'db.getSiblingDB("guitaralchemist").tabs.find().forEach(t=>print(EJSON.stringify({_id:t._id, sourceId:t.sourceId, externalId:t.externalId, format:t.format, contentLength:(t.content||"").length})))' > "$x\tabs.jsonl"
```

## Result files

| File | Content |
|---|---|
| `relational-load.json` | Rows read / inserted / rejected per table and rule, independent per-rule audits |
| `relational-rejects.csv` | Every rejected row with the violated constraint (chord templates, voicings, tuning strings) |
| `relational-sizes.csv` | Table and index bytes per table |
| `relational-queries.csv` | Representative queries: client p50/p95/p99 over 50 runs, server execution p50/p95 over 20 runs |
| `queue-runs.jsonl` | One record per queue run: correctness counters, throughput, end-to-end and service latency percentiles |
| `raw/queue-*-jobs.csv` | Per-job latencies for the paced (latency) runs |
| `raw/queue-*.log` | Worker stdout (claimed / completed / failed / lease_lost / db_errors every 2 s) |
| `cache-runs.jsonl` | Logged vs UNLOGGED vs HybridCache L1: ops/s, get/set latency, WAL bytes |
| `cache-crash-test.jsonl` | Row counts after fill, clean restart, and SIGKILL + crash recovery |
| `transcript-*.jsonl` | Parity, two-writer concurrency, and kill-during-write results |

## Limits

- One host, one Docker Desktop VM, default PostgreSQL settings, 2 vCPU / 2 GB for the database.
  Absolute numbers are round-trip bound and say little about a tuned or remote server.
- A container SIGKILL is a process crash. The WSL2 page cache survives it, so this does not test power
  loss or `fsync` behaviour of the storage stack.
- The relational load inserts row by row to capture each rejected row; its duration is not a bulk-load
  benchmark (`COPY` would be the production path).
- Redis was not measured: nothing runs it in dev or prod today (Aspire is not running, PROD sets no
  connection string), and the only Redis-protocol server on the host is `ga-falkordb`, which this spike
  must not touch.
