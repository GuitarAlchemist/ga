-- Q1: rank files by Survived + NoCoverage ("uncovered"); outcomes reported separately.
-- Param: mutation_json (set by run.py). Missing outcome key => NULL in JSON; shown as 0 via COALESCE
-- but `has_*` is not needed: Stryker omits zero-count keys.
WITH f AS (
  SELECT unnest(files) AS x FROM read_json_auto(getvariable('mutation_json'))
)
SELECT x.file AS file,
       COALESCE(x.counts.Killed, 0)     AS killed,
       COALESCE(x.counts.Survived, 0)   AS survived,
       COALESCE(x.counts.NoCoverage, 0) AS uncovered,
       COALESCE(x.counts.Timeout, 0)    AS timeout,
       COALESCE(x.counts.Survived, 0) + COALESCE(x.counts.NoCoverage, 0) AS survived_plus_uncovered,
       x.score AS reported_score
FROM f
ORDER BY survived_plus_uncovered DESC, file;
