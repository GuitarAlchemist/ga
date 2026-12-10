# #997 — DuckDB mutation × dependency evidence (evidence-only experiment)

Draft, evidence-only. No workflow changes, no new persistence/server/paid API, nothing merged or deployed.

## Provenance

| Item | Value |
|---|---|
| Mutation snapshot | `state/quality/mutation/2026-12-06.json` (Stryker, commit `55ab817675a319299cad7e37536db42e8b92607e`) |
| Dependency graph | static XML parse of every `*.csproj`/`*.fsproj` `<ProjectReference>` **read at the same SHA** via `git show 55ab817…` (fetched with `git fetch --depth=1 origin 55ab817…`) → graph ref == mutation commit, so `graph_commit_match = True` |
| Engine | DuckDB **2.0.1** (Python package, GitHub Actions runner) |
| Graph size | 104 projects, 239 resolved edges, 1 `ProjectReference` target not found in the tree at that SHA (dropped, not guessed) |

## Reproduce

```bash
python3 -m venv /tmp/venv && /tmp/venv/bin/pip install duckdb==2.0.1
git fetch --depth=1 origin 55ab817675a319299cad7e37536db42e8b92607e
S=55ab817675a319299cad7e37536db42e8b92607e; D=docs/research/duckdb-mutation-dependency-997
mkdir -p $D/results/graph
/tmp/venv/bin/python $D/extract_project_graph.py $S $D/results/graph
/tmp/venv/bin/python $D/run.py state/quality/mutation/2026-12-06.json $D/results/graph $S $D/results
/tmp/venv/bin/python $D/test_fixture.py      # deterministic fixture test
```

Files: `q1_mutation_rank.sql`, `q2_join_dependency.sql` (exact SQL), `results/*.md` (rows as emitted), `fixture/` + `test_fixture.py`.

## Q1 — real simple query (SQL: `q1_mutation_rank.sql`)

| file | killed | survived | uncovered | timeout | survived_plus_uncovered | reported_score |
|---|---|---|---|---|---|---|
| Common/GA.Business.ML/Agents/Skills/ModesSkill.cs | 406 | 297 | 91 | 0 | 388 | 51.13 |
| Common/GA.Business.ML/Agents/Skills/CapoSkill.cs | 239 | 200 | 63 | 0 | 263 | 47.61 |
| Common/GA.Business.ML/Search/TypedMusicalQueryExtractor.cs | 105 | 101 | 1 | 2 | 102 | 51.2 |
| Common/GA.Business.ML/Agents/ChordVocabulary.cs | 392 | 42 | 1 | 0 | 43 | 90.11 |
| Common/GA.Business.ML/Agents/Mcp/ChordSpelling.cs | 12 | 1 | 7 | 0 | 8 | 60.0 |
| Common/GA.Business.ML/Agents/FretDiagram.cs | 14 | 0 | 0 | 0 | 0 | 100.0 |

Sanity (hand-checked against the snapshot's top-level `counts`, not part of the SQL): per-file sums equal the totals — Killed 1168, Survived 641, NoCoverage 163, Timeout 2 — so the 6 files account for all counted outcomes. `CompileError` (381) and `Ignored` (90) are excluded from rank and from the outcome columns.

## Q2 — join with dependency evidence (SQL: `q2_join_dependency.sql`)

Identity key: file → project = csproj whose directory is the longest path prefix of the file. File-level columns (`survived`, `uncovered`, …) and project-level columns (`fan_in` = distinct projects directly referencing it, `fan_out`) are kept separate; no project mutation score and no composite score is computed.

| file | project | survived | uncovered | killed | timeout | fan_in | fan_out | mutation_commit | graph_ref | graph_commit_match | missing |
|---|---|---|---|---|---|---|---|---|---|---|---|
| Common/GA.Business.ML/Agents/Skills/ModesSkill.cs | Common/GA.Business.ML/GA.Business.ML.csproj | 297 | 91 | 406 | 0 | 17 | 9 | 55ab817675a319299cad7e37536db42e8b92607e | 55ab817675a319299cad7e37536db42e8b92607e | True |  |
| Common/GA.Business.ML/Agents/Skills/CapoSkill.cs | Common/GA.Business.ML/GA.Business.ML.csproj | 200 | 63 | 239 | 0 | 17 | 9 | 55ab817675a319299cad7e37536db42e8b92607e | 55ab817675a319299cad7e37536db42e8b92607e | True |  |
| Common/GA.Business.ML/Search/TypedMusicalQueryExtractor.cs | Common/GA.Business.ML/GA.Business.ML.csproj | 101 | 1 | 105 | 2 | 17 | 9 | 55ab817675a319299cad7e37536db42e8b92607e | 55ab817675a319299cad7e37536db42e8b92607e | True |  |
| Common/GA.Business.ML/Agents/ChordVocabulary.cs | Common/GA.Business.ML/GA.Business.ML.csproj | 42 | 1 | 392 | 0 | 17 | 9 | 55ab817675a319299cad7e37536db42e8b92607e | 55ab817675a319299cad7e37536db42e8b92607e | True |  |
| Common/GA.Business.ML/Agents/Mcp/ChordSpelling.cs | Common/GA.Business.ML/GA.Business.ML.csproj | 1 | 7 | 12 | 0 | 17 | 9 | 55ab817675a319299cad7e37536db42e8b92607e | 55ab817675a319299cad7e37536db42e8b92607e | True |  |
| Common/GA.Business.ML/Agents/FretDiagram.cs | Common/GA.Business.ML/GA.Business.ML.csproj | 0 | 0 | 14 | 0 | 17 | 9 | 55ab817675a319299cad7e37536db42e8b92607e | 55ab817675a319299cad7e37536db42e8b92607e | True |  |

### Reading the result
All 6 files map to one project (`GA.Business.ML`, direct fan-in 17, fan-out 9), so **fan-in does not discriminate between files here**; the ranking is entirely driven by file-level Survived+NoCoverage. Top opportunities: `ModesSkill.cs` (388), `CapoSkill.cs` (263), `TypedMusicalQueryExtractor.cs` (102). That is the honest finding: with a single-project sample the join confirms plumbing works but adds no extra ranking signal yet.

### Missing evidence / limitations / denominators
- Snapshot covers **6 files** only (the narrow AFK ML profile), not the repo; fan-in is for the one project they share.
- Fan-in is **direct** `ProjectReference` only (no transitive closure, no package refs, no runtime/DI coupling). 1 unresolved reference dropped.
- "Uncovered" = Stryker `NoCoverage`. `CompileError` (381) and `Ignored` (90) are not in Survived/Uncovered/Killed; the reported `score` is Stryker's, not recomputed.
- Zero-count outcomes are absent in the JSON; treated as 0 (COALESCE). A file missing from the graph is flagged `project-not-found`, not imputed.
- CI/PR evidence **not joined**: the snapshots carry no reliable PR/job key beyond `commit`, so per the issue it is omitted.
- Existing `QualityLens` (DuckDB.NET 1.5.3) only opens the prebuilt `quality.duckdb` read-only and `build-views.sql` has no mutation table; I did not run it, and ran DuckDB 2.0.1 via Python instead (a different binding/version from the .NET one). Reusing QualityLens would need a `mutation_files` table added to `build-views.sql` — not done to keep the change surgical.

## IX follow-on proposal (no implementation)
`../ix` (ix-duck) is not checked out on this runner, so I could not inspect it. Proposal only: once the sample spans many projects, test whether PageRank/betweenness or community clustering on the edge list (`results/graph/edges.csv`) re-orders the top-N versus plain fan-in. Today (1 project) it cannot be evaluated.

## Skills
`tdd` and `improve-codebase-architecture` exist in the repo skill list; `codebase-design` does not. I used a tracer-bullet order (Q1 → Q2 → fixture) without invoking them interactively.

## Retro
- Worked: shallow clone didn't block — fetching the one mutation SHA made the graph contemporaneous. Pinning the graph ref beats labelling a mismatch.
- Friction: `getvariable()` in `read_json_auto` is fine, but Stryker's JSON omits zero-count keys and `score` may be absent in other producers; the fixture caught the latter.
- Next: add `mutation_files` to `build-views.sql` so QualityLens can query it; extend mutation runs beyond one project before judging graph metrics.
