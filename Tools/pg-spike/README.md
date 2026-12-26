# pg-spike: PostgreSQL + pgvector against the OPTK file index

Throwaway spike tooling for the study
[`docs/research/2026-12-05-pgvector-optick-retrieval.md`](../../docs/research/2026-12-05-pgvector-optick-retrieval.md).
Not part of `AllProjects.slnx`; nothing in production references it.

- `*.go` (module `github.com/GuitarAlchemist/ga/Tools/pg-spike`, pgx v5.13.0, pgvector-go v0.4.1):
  OPTK v4 reader (validated against the C# reader), loader, equivalence check, recall,
  benchmarks, full-text and hybrid experiments.
- `baseline-cs/`: C# harness that calls the production code by reflection
  (`OptickSearchStrategy.SearchInternal`, `ApplyFilters`, `ParseChordName`,
  `HybridSearchAsync`, `MusicalQueryEncoder`). It is the ground truth and the C# timing baseline.

Raw results: `state/research/pgvector-optick-retrieval/`, including the query set (`queries.jsonl`) and
the C# truth files `truth_top50.jsonl` and `truth_hybrid.jsonl`. `truth_pool4096.jsonl` (53 MB) and `rows_cs.csv`
(25 MB) are not committed; step 2 and step 3 regenerate them deterministically.

## Machine and limits (runs 2026-12-01 to 2026-12-05)

- Intel Core Ultra 9 285K (24 logical CPUs, 8 P + 16 E cores), Windows 11 Pro 10.0.26300,
  Docker Desktop (WSL2 backend), Go 1.27.1, .NET SDK 10.0.115.
- PostgreSQL: image `pgvector/pgvector:0.8.6-pg18-trixie` (PostgreSQL 18.6, pgvector 0.8.6,
  unaccent 1.1), container `ga-pg-spike`, network `ga-pg-spike-net`, `127.0.0.1:55432` only,
  `--cpus 4 --memory 4g --memory-swap 4g --shm-size 1g`, volume `ga-pg-spike-data`.
  Server settings: `shared_buffers=1GB effective_cache_size=3GB work_mem=64MB
  maintenance_work_mem=1GB max_parallel_workers_per_gather=4 max_parallel_workers=4
  max_parallel_maintenance_workers=3 jit=off`.
- C# baseline: process affinity `0xF` (4 logical CPUs) set by the harness and
  `DOTNET_PROCESSOR_COUNT=4`. Memory was not capped (the OPTK file is an mmap, about 240 MB
  resident). `--cpus 4` is a CFS quota over all cores while affinity pins 4 specific CPUs;
  the two limits are comparable, not identical.
- Index under test: a copy of `state/voicings/optick.index` (SHA-256
  `0A01020CD9D0277D6835B251188A08448CC5FAA10B1C62F0A5F49898B973D583`, 243,205,144 bytes,
  414,564 voicings, dim 124, schema hash `37CD8ECF`). The original file is only read.

## Reproduce

PowerShell, absolute paths. `$X` is the Go binary, `$W` a scratch directory, `$R` the results directory.

```powershell
$I = 'C:/tmp/pg-spike-data/optick.index'          # copy of state/voicings/optick.index
$W = 'C:/tmp/pg-spike-data/work'; $X = 'C:/tmp/pg-spike-data/pgspike.exe'
$R = '<repo>/state/research/pgvector-optick-retrieval'
$env:DOTNET_PROCESSOR_COUNT = '4'

# 0. container (fresh volume)
docker network create ga-pg-spike-net
docker volume create ga-pg-spike-data
docker run -d --name ga-pg-spike --network ga-pg-spike-net -p 127.0.0.1:55432:5432 `
  --cpus 4 --memory 4g --memory-swap 4g --shm-size 1g -v ga-pg-spike-data:/var/lib/postgresql `
  -e POSTGRES_PASSWORD=spike -e POSTGRES_USER=spike -e POSTGRES_DB=optick `
  pgvector/pgvector:0.8.6-pg18-trixie -c shared_buffers=1GB -c effective_cache_size=3GB `
  -c work_mem=64MB -c maintenance_work_mem=1GB -c max_parallel_workers_per_gather=4 `
  -c max_parallel_workers=4 -c max_worker_processes=8 -c max_parallel_maintenance_workers=3 `
  -c jit=off -c max_connections=50
docker exec ga-pg-spike psql -U spike -d optick -c "CREATE EXTENSION vector; CREATE EXTENSION unaccent;"

# 1. build
dotnet build Tools/pg-spike/baseline-cs/PgSpikeBaseline.csproj -c Release -o C:/tmp/pg-spike-data/bin
go -C Tools/pg-spike build -o $X .
$CS = 'C:/tmp/pg-spike-data/bin/PgSpikeBaseline.dll'

# 2. C# side: per-row ParseChordName + vector checksums, chord-symbol queries
dotnet $CS rows $I $W/rows_cs.csv
dotnet $CS encode $W/chord_queries.jsonl

# 3. reader parity, load, query set, ground truth
& $X verify $I $W/rows_cs.csv
& $X load $I $W/rows_cs.csv $R/ingest.csv
& $X verify-loaded $I 2000
& $X queries $I $W/chord_queries.jsonl $W/queries.jsonl
dotnet $CS truth $I $W/queries.jsonl $W          # truth_top50 / truth_pool4096 / truth_hybrid
& $X sizes $R/sizes.csv after_load
& $X index btree $R/ingest.csv; & $X index fts $R/ingest.csv

# 4. semantics, exact scan, hybrid, full text (no ANN index present)
& $X equiv $I $W/queries.jsonl $W/truth_top50.jsonl $R
& $X recall $W/queries.jsonl $W $R exact - pool
& $X hybrid $W/queries.jsonl $W $R
& $X fts $W/queries.jsonl $W $R

# 5. bench subsets: every 2nd query (504) and every 2nd chord query (204)
$q = Get-Content $W/queries.jsonl
$q | ? { $_ -match '"kind":"chord"' } | Set-Content $W/queries_chord.jsonl
$i = 0; $q | % { if ($i % 2 -eq 0) { $_ }; $i++ } | Set-Content $W/queries_bench.jsonl
$i = 0; Get-Content $W/queries_chord.jsonl | % { if ($i % 2 -eq 0) { $_ }; $i++ } | Set-Content $W/queries_bench_chord.jsonl
dotnet $CS bench $I $W/queries_bench.jsonl $R/bench_csharp_k10.csv 5 1,4,16 10
dotnet $CS bench $I $W/queries_bench_chord.jsonl $R/bench_csharp_k4096.csv 5 1,4,16 4096
1..5 | % { dotnet $CS cold $I $W/queries_bench.jsonl $R/cold_csharp.csv 10 }
& $X bench $W/queries_bench.jsonl $R/bench_pg_k10.csv exact 0 5 1,4,16 10 1
& $X bench $W/queries_bench_chord.jsonl $R/bench_pg_k4096.csv exact 0 5 1,4,16 4096 1
& $X restart $R/restart_pg.csv 5 $W/queries_bench.jsonl     # with no ANN index: exact

# 6. HNSW, then IVFFlat (one ANN index at a time so the planner cannot mix them)
& $X index hnsw $R/ingest.csv; & $X sizes $R/sizes.csv with_hnsw
& $X recall $W/queries.jsonl $W $R hnsw 40,100,200,400 pool
& $X bench $W/queries_bench.jsonl $R/bench_pg_k10.csv hnsw 100 5 1,4,16 10 1
& $X bench $W/queries_bench_chord.jsonl $R/bench_pg_k4096.csv hnsw 100 5 1,4,16 4096 1
& $X restart $R/restart_pg.csv 5 $W/queries_bench.jsonl
& $X index drop-hnsw $R/ingest.csv
& $X index ivfflat $R/ingest.csv; & $X sizes $R/sizes.csv with_ivfflat
& $X recall $W/queries.jsonl $W $R ivfflat 10,20,40 pool
& $X bench $W/queries_bench.jsonl $R/bench_pg_k10.csv ivfflat 20 5 1,4,16 10 1

# 7. summary
& $X summarize $R/bench_summary.csv $R/bench_csharp_k10.csv $R/bench_pg_k10.csv
& $X summarize $R/bench_summary_k4096.csv $R/bench_csharp_k4096.csv $R/bench_pg_k4096.csv

# teardown (keep the volume to reproduce without reloading)
docker stop ga-pg-spike
```

Latencies in Go use `QueryPerformanceCounter` (`clock_windows.go`): Go's monotonic clock on
Windows ticks at about 0.5 ms, too coarse for HNSW queries. C# uses `Stopwatch` (also QPC).
