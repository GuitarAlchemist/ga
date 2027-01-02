-- Experiment 3: durable job queue. Recreated before every run.
DROP SCHEMA IF EXISTS jobs CASCADE;
CREATE SCHEMA jobs;

CREATE TABLE jobs.job (
  id              bigserial PRIMARY KEY,
  queue           text        NOT NULL,
  idempotency_key text        NOT NULL,
  payload         jsonb       NOT NULL,
  status          text        NOT NULL DEFAULT 'ready'
                  CHECK (status IN ('ready', 'running', 'done', 'dead')),
  attempts        int         NOT NULL DEFAULT 0,
  max_attempts    int         NOT NULL DEFAULT 5 CHECK (max_attempts >= 1),
  run_at          timestamptz NOT NULL DEFAULT clock_timestamp(),
  lease_owner     text,
  lease_until     timestamptz,
  last_error      text,
  created_at      timestamptz NOT NULL DEFAULT clock_timestamp(),
  started_at      timestamptz,
  finished_at     timestamptz,
  -- Idempotent enqueue: a second enqueue with the same key is a no-op.
  CONSTRAINT job_idempotency UNIQUE (queue, idempotency_key),
  -- A lease exists exactly while the job is running.
  CONSTRAINT job_lease_consistent CHECK ((status = 'running') = (lease_until IS NOT NULL))
);
-- Claim paths: ready jobs whose run_at has passed, and running jobs whose
-- lease expired (the worker died or stalled).
CREATE INDEX job_ready   ON jobs.job (queue, run_at, id) WHERE status = 'ready';
CREATE INDEX job_expired ON jobs.job (queue, lease_until)  WHERE status = 'running';

CREATE TABLE jobs.dead_letter (
  job_id          bigint PRIMARY KEY REFERENCES jobs.job(id),
  queue           text   NOT NULL,
  idempotency_key text   NOT NULL,
  attempts        int    NOT NULL,
  last_error      text,
  dead_at         timestamptz NOT NULL DEFAULT clock_timestamp()
);

-- The job's effect, written in the SAME transaction that marks the job done
-- (fenced on the attempt number). No unique constraint on purpose: a
-- duplicate effect must be observable, not silently rejected.
CREATE TABLE jobs.effect (
  id         bigserial PRIMARY KEY,
  job_id     bigint NOT NULL,
  worker     text   NOT NULL,
  attempt    int    NOT NULL,
  applied_at timestamptz NOT NULL DEFAULT clock_timestamp()
);

-- A simulated NON-transactional side effect (think: an HTTP call or a file
-- write), committed on its own before the completion transaction. This is
-- what at-least-once delivery looks like without an idempotent receiver.
CREATE TABLE jobs.external_effect (
  id         bigserial PRIMARY KEY,
  job_id     bigint NOT NULL,
  worker     text   NOT NULL,
  attempt    int    NOT NULL,
  applied_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
