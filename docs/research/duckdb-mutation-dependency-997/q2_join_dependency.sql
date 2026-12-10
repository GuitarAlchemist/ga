-- Q2: join file-level mutation evidence to project-level fan-in on explicit identity.
-- Identity: project = csproj whose directory is the LONGEST path prefix of the file.
-- Keys: mutation.commit must equal graph ref (checked, emitted as graph_commit_match).
-- Measurements stay in separate columns: file-level (survived/uncovered) vs project-level (fan_in/fan_out).
-- No composite score. Missing evidence is listed in `missing` rather than imputed.
-- Variables: mutation_json, graph_dir, graph_ref.
CREATE OR REPLACE TEMP TABLE projects AS SELECT * FROM read_csv(getvariable('graph_dir') || '/projects.csv');
CREATE OR REPLACE TEMP TABLE edges    AS SELECT * FROM read_csv(getvariable('graph_dir') || '/edges.csv');
CREATE OR REPLACE TEMP TABLE m AS
  SELECT json_extract_string(j, '$.commit') AS commit, unnest(from_json(json_extract(j, '$.files'), '["JSON"]')) AS fj
  FROM (SELECT content AS j FROM read_text(getvariable('mutation_json')));
CREATE OR REPLACE TEMP TABLE mf AS
  SELECT commit,
         json_extract_string(fj, '$.file') AS file,
         COALESCE(json_extract(fj, '$.counts.Killed')::INT, 0)     AS killed,
         COALESCE(json_extract(fj, '$.counts.Survived')::INT, 0)   AS survived,
         COALESCE(json_extract(fj, '$.counts.NoCoverage')::INT, 0) AS uncovered,
         COALESCE(json_extract(fj, '$.counts.Timeout')::INT, 0)    AS timeout
  FROM m;
CREATE OR REPLACE TEMP TABLE file_project AS
  SELECT mf.file, p.project, length(regexp_replace(p.project, '/[^/]+$', '')) AS plen
  FROM mf LEFT JOIN projects p
    ON starts_with(mf.file, regexp_replace(p.project, '[^/]+$', ''))
  QUALIFY row_number() OVER (PARTITION BY mf.file ORDER BY plen DESC NULLS LAST) = 1;
CREATE OR REPLACE TEMP TABLE degree AS
  SELECT p.project,
         (SELECT count(DISTINCT from_project) FROM edges e WHERE e.to_project = p.project) AS fan_in,
         (SELECT count(DISTINCT to_project)   FROM edges e WHERE e.from_project = p.project) AS fan_out
  FROM projects p;
SELECT mf.file, fp.project,
       mf.survived, mf.uncovered, mf.killed, mf.timeout,
       d.fan_in, d.fan_out,
       mf.commit AS mutation_commit,
       getvariable('graph_ref') AS graph_ref,
       mf.commit = getvariable('graph_ref') AS graph_commit_match,
       CASE WHEN fp.project IS NULL THEN 'project-not-found'
            WHEN mf.commit <> getvariable('graph_ref') THEN 'graph-ref-differs-from-mutation-commit'
            ELSE '' END AS missing
FROM mf JOIN file_project fp USING (file) LEFT JOIN degree d ON d.project = fp.project
ORDER BY mf.survived + mf.uncovered DESC, d.fan_in DESC NULLS LAST, mf.file;
