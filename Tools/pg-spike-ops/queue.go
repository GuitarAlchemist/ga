package main

import (
	"context"
	_ "embed"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"math/rand/v2"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"sync/atomic"
	"time"

	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgxpool"
)

//go:embed sql/queue.sql
var queueSQL string

const queueName = "spike"
const notifyChannel = "jobs_ready"

// jobPayload drives the simulated work: the job fails while its attempt
// number is <= FailTimes, then succeeds. FailTimes >= max_attempts makes a
// poison job that must end in the dead-letter table.
type jobPayload struct {
	FailTimes int `json:"fail_times"`
	WorkMs    int `json:"work_ms"`
}

// ── Worker process ─────────────────────────────────────────────────────────

func runQueueWorker(args []string) error {
	fs := flag.NewFlagSet("queue-worker", flag.ExitOnError)
	id := fs.String("id", "w0", "worker id (lease owner)")
	lease := fs.Duration("lease", 2*time.Second, "visibility timeout")
	poll := fs.Duration("poll", 500*time.Millisecond, "poll interval when idle (always on)")
	listen := fs.Bool("listen", true, "use LISTEN/NOTIFY as a wake-up hint")
	backoffBase := fs.Duration("backoff", 20*time.Millisecond, "retry backoff base (doubles per attempt, capped at 2s)")
	_ = fs.Parse(args)

	ctx := context.Background()
	var pool *pgxpool.Pool
	for {
		p, err := connect(ctx, 2)
		if err == nil {
			pool = p
			break
		}
		time.Sleep(200 * time.Millisecond)
	}
	defer pool.Close()

	wake := make(chan struct{}, 1)
	if *listen {
		go listenLoop(ctx, wake)
	}
	var claimed, completed, failed, leaseLost, dbErrors atomic.Int64
	go func() {
		for range time.Tick(2 * time.Second) {
			fmt.Printf("%s stats claimed=%d completed=%d failed=%d lease_lost=%d db_errors=%d\n",
				time.Now().UTC().Format(time.RFC3339Nano), claimed.Load(), completed.Load(), failed.Load(), leaseLost.Load(), dbErrors.Load())
		}
	}()

	leaseSQL := fmt.Sprintf("%d milliseconds", lease.Milliseconds())
	for {
		var jobID int64
		var attempt, maxAttempts int
		var payload jobPayload
		err := pool.QueryRow(ctx, `
			WITH c AS (
			  SELECT id FROM jobs.job
			  WHERE queue = $1
			    AND ((status = 'ready' AND run_at <= clock_timestamp())
			      OR (status = 'running' AND lease_until < clock_timestamp()))
			  ORDER BY run_at, id
			  FOR UPDATE SKIP LOCKED
			  LIMIT 1)
			UPDATE jobs.job j
			   SET status = 'running', attempts = j.attempts + 1, lease_owner = $2,
			       lease_until = clock_timestamp() + $3::interval, started_at = clock_timestamp()
			  FROM c WHERE j.id = c.id
			RETURNING j.id, j.attempts, j.max_attempts, j.payload`,
			queueName, *id, leaseSQL).Scan(&jobID, &attempt, &maxAttempts, &payload)
		if errors.Is(err, pgx.ErrNoRows) {
			select { // idle: a notification is only a hint, the timer always fires
			case <-wake:
			case <-time.After(*poll):
			}
			continue
		}
		if err != nil {
			dbErrors.Add(1)
			time.Sleep(200 * time.Millisecond)
			continue
		}
		claimed.Add(1)

		if attempt > maxAttempts { // attempts burned by crashes: dead-letter it
			if err := finishFailed(ctx, pool, jobID, attempt, "max attempts exceeded after lease expiry", *backoffBase); err != nil {
				dbErrors.Add(1)
			}
			failed.Add(1)
			continue
		}
		time.Sleep(time.Duration(payload.WorkMs) * time.Millisecond)

		if attempt <= payload.FailTimes {
			if err := finishFailed(ctx, pool, jobID, attempt, fmt.Sprintf("simulated failure on attempt %d", attempt), *backoffBase); err != nil {
				dbErrors.Add(1)
			}
			failed.Add(1)
			continue
		}

		// Non-transactional side effect first (at-least-once by nature).
		if _, err := pool.Exec(ctx, `INSERT INTO jobs.external_effect(job_id, worker, attempt) VALUES ($1,$2,$3)`,
			jobID, *id, attempt); err != nil {
			dbErrors.Add(1)
			continue // lease expiry will hand the job to someone else
		}
		ok, err := complete(ctx, pool, jobID, *id, attempt)
		switch {
		case err != nil:
			dbErrors.Add(1)
		case !ok:
			leaseLost.Add(1)
		default:
			completed.Add(1)
		}
	}
}

// complete writes the effect and marks the job done in ONE transaction,
// fenced on the attempt number so a worker whose lease was taken over cannot
// commit a second effect.
func complete(ctx context.Context, pool *pgxpool.Pool, jobID int64, worker string, attempt int) (bool, error) {
	tx, err := pool.Begin(ctx)
	if err != nil {
		return false, err
	}
	defer tx.Rollback(ctx)
	if _, err := tx.Exec(ctx, `INSERT INTO jobs.effect(job_id, worker, attempt) VALUES ($1,$2,$3)`, jobID, worker, attempt); err != nil {
		return false, err
	}
	tag, err := tx.Exec(ctx, `
		UPDATE jobs.job SET status = 'done', finished_at = clock_timestamp(), lease_owner = NULL, lease_until = NULL
		WHERE id = $1 AND status = 'running' AND attempts = $2`, jobID, attempt)
	if err != nil {
		return false, err
	}
	if tag.RowsAffected() != 1 {
		return false, nil // lease lost: rollback discards the effect
	}
	return true, tx.Commit(ctx)
}

// finishFailed schedules a retry with exponential backoff, or moves the job
// to the dead-letter table once max_attempts is reached.
func finishFailed(ctx context.Context, pool *pgxpool.Pool, jobID int64, attempt int, msg string, base time.Duration) error {
	backoff := base * time.Duration(1<<min(attempt-1, 10))
	if backoff > 2*time.Second {
		backoff = 2 * time.Second
	}
	backoff += time.Duration(rand.Int64N(int64(base))) // jitter
	tx, err := pool.Begin(ctx)
	if err != nil {
		return err
	}
	defer tx.Rollback(ctx)
	var status string
	err = tx.QueryRow(ctx, `
		UPDATE jobs.job
		   SET status = CASE WHEN attempts >= max_attempts THEN 'dead' ELSE 'ready' END,
		       run_at = clock_timestamp() + $3::interval,
		       finished_at = CASE WHEN attempts >= max_attempts THEN clock_timestamp() END,
		       lease_owner = NULL, lease_until = NULL, last_error = $4
		 WHERE id = $1 AND status = 'running' AND attempts = $2
		RETURNING status`, jobID, attempt, fmt.Sprintf("%d milliseconds", backoff.Milliseconds()), msg).Scan(&status)
	if errors.Is(err, pgx.ErrNoRows) {
		return nil // lease lost
	}
	if err != nil {
		return err
	}
	if status == "dead" {
		if _, err := tx.Exec(ctx, `
			INSERT INTO jobs.dead_letter(job_id, queue, idempotency_key, attempts, last_error)
			SELECT id, queue, idempotency_key, attempts, last_error FROM jobs.job WHERE id = $1`, jobID); err != nil {
			return err
		}
	}
	return tx.Commit(ctx)
}

// listenLoop keeps a dedicated LISTEN connection alive and turns each
// notification into a non-blocking wake-up. Losing it only costs latency.
func listenLoop(ctx context.Context, wake chan<- struct{}) {
	for {
		conn, err := pgx.Connect(ctx, dsn())
		if err != nil {
			time.Sleep(500 * time.Millisecond)
			continue
		}
		if _, err := conn.Exec(ctx, "LISTEN "+notifyChannel); err != nil {
			conn.Close(ctx)
			time.Sleep(500 * time.Millisecond)
			continue
		}
		for {
			if _, err := conn.WaitForNotification(ctx); err != nil {
				break
			}
			select {
			case wake <- struct{}{}:
			default:
			}
		}
		conn.Close(ctx)
		time.Sleep(200 * time.Millisecond)
	}
}

// ── Orchestrator ──────────────────────────────────────────────────────────

type queueRun struct {
	Scenario        string  `json:"scenario"`
	Run             int     `json:"run"`
	Workers         int     `json:"workers"`
	Jobs            int     `json:"jobs"`
	RatePerSec      int     `json:"enqueue_rate_per_sec"`
	Notify          bool    `json:"notify"`
	LeaseMs         int64   `json:"lease_ms"`
	PollMs          int64   `json:"poll_ms"`
	EnqueueAttempts int     `json:"enqueue_attempts"`
	JobRows         int     `json:"job_rows"`
	ExpectedDone    int     `json:"expected_done"`
	ExpectedDead    int     `json:"expected_dead"`
	Done            int     `json:"done"`
	Dead            int     `json:"dead"`
	DeadLetterRows  int     `json:"dead_letter_rows"`
	NotTerminal     int     `json:"not_terminal"`
	EffectJobs      int     `json:"effect_distinct_jobs"`
	EffectDupJobs   int     `json:"effect_duplicate_jobs"`
	EffectOnNotDone int     `json:"effect_on_not_done_jobs"`
	LostEffects     int     `json:"lost_effects"`
	ExtDupJobs      int     `json:"external_effect_duplicate_jobs"`
	ExtDupRows      int     `json:"external_effect_duplicate_rows"`
	TotalAttempts   int     `json:"total_attempts"`
	Event           string  `json:"event,omitempty"`
	EventAtDonePct  float64 `json:"event_at_done_pct,omitempty"`
	DrainSeconds    float64 `json:"drain_seconds"`
	ThroughputPerS  float64 `json:"throughput_jobs_per_sec"`
	EndToEnd        pct     `json:"end_to_end_latency"`
	Service         pct     `json:"service_latency"`
	TimedOut        bool    `json:"timed_out"`
	Pass            bool    `json:"pass"`
}

func runQueue(args []string) error {
	fs := flag.NewFlagSet("queue", flag.ExitOnError)
	scenario := fs.String("scenario", "steady", "steady|worker-crash|db-restart")
	workers := fs.Int("workers", 4, "worker processes")
	jobs := fs.Int("jobs", 5000, "distinct jobs per run")
	runs := fs.Int("runs", 5, "repetitions")
	rate := fs.Int("rate", 0, "enqueue rate per second (0 = enqueue everything up front)")
	notify := fs.Bool("notify", true, "send NOTIFY on enqueue (false = workers must rely on polling)")
	workMs := fs.Int("work-ms", 1, "simulated work per job")
	lease := fs.Duration("lease", 2*time.Second, "visibility timeout")
	poll := fs.Duration("poll", 500*time.Millisecond, "worker idle poll interval")
	dupFrac := fs.Float64("dup-frac", 0.1, "fraction of jobs enqueued a second time with the same idempotency key")
	retryFrac := fs.Float64("retry-frac", 0.07, "fraction of jobs that fail 1-2 times before succeeding")
	poisonFrac := fs.Float64("poison-frac", 0.02, "fraction of jobs that always fail (dead letter)")
	timeout := fs.Duration("timeout", 5*time.Minute, "per-run timeout")
	outDir := fs.String("out", "", "results directory")
	label := fs.String("label", "", "label suffix for result files")
	_ = fs.Parse(args)
	if *outDir == "" {
		return errors.New("-out is required")
	}
	self, err := os.Executable()
	if err != nil {
		return err
	}
	name := *scenario
	if *label != "" {
		name += "-" + *label
	}
	for r := 1; r <= *runs; r++ {
		res, err := queueOnce(self, name, *scenario, r, *workers, *jobs, *rate, *notify, *workMs, *lease, *poll,
			*dupFrac, *retryFrac, *poisonFrac, *timeout, *outDir)
		if err != nil {
			return fmt.Errorf("run %d: %w", r, err)
		}
		if err := appendJSONL(filepath.Join(*outDir, "queue-runs.jsonl"), res); err != nil {
			return err
		}
		fmt.Printf("%s run=%d pass=%v done=%d/%d dead=%d/%d dupEffects=%d lost=%d extDup=%d thr=%.0f/s e2e p50=%.1f p95=%.1f p99=%.1f ms drain=%.1fs %s\n",
			name, r, res.Pass, res.Done, res.ExpectedDone, res.Dead, res.ExpectedDead, res.EffectDupJobs, res.LostEffects,
			res.ExtDupJobs, res.ThroughputPerS, res.EndToEnd.P50, res.EndToEnd.P95, res.EndToEnd.P99, res.DrainSeconds, res.Event)
	}
	return nil
}

func queueOnce(self, name, scenario string, run, nWorkers, nJobs, rate int, notify bool, workMs int,
	lease, poll time.Duration, dupFrac, retryFrac, poisonFrac float64, timeout time.Duration, outDir string) (*queueRun, error) {
	ctx := context.Background()
	if err := waitForDB(ctx, 60*time.Second); err != nil {
		return nil, err
	}
	pool, err := connect(ctx, 4)
	if err != nil {
		return nil, err
	}
	if _, err := pool.Exec(ctx, queueSQL); err != nil {
		pool.Close()
		return nil, err
	}
	pool.Close()

	res := &queueRun{Scenario: name, Run: run, Workers: nWorkers, Jobs: nJobs, RatePerSec: rate, Notify: notify,
		LeaseMs: lease.Milliseconds(), PollMs: poll.Milliseconds()}

	// Deterministic job mix per run.
	rng := rand.New(rand.NewPCG(uint64(run), 42))
	payloads := make([]jobPayload, nJobs)
	for i := range payloads {
		u := rng.Float64()
		switch {
		case u < poisonFrac:
			payloads[i] = jobPayload{FailTimes: 99, WorkMs: workMs}
			res.ExpectedDead++
		case u < poisonFrac+retryFrac:
			payloads[i] = jobPayload{FailTimes: 1 + rng.IntN(2), WorkMs: workMs}
			res.ExpectedDone++
		default:
			payloads[i] = jobPayload{WorkMs: workMs}
			res.ExpectedDone++
		}
	}

	rawDir := filepath.Join(outDir, "raw")
	_ = os.MkdirAll(rawDir, 0o755)
	var procs []*exec.Cmd
	startWorker := func(i int) error {
		logf, err := os.Create(filepath.Join(rawDir, fmt.Sprintf("queue-%s-run%d-w%d.log", name, run, i)))
		if err != nil {
			return err
		}
		cmd := exec.Command(self, "queue-worker", "-id", fmt.Sprintf("w%d", i), "-lease", lease.String(),
			"-poll", poll.String(), "-listen=true")
		cmd.Stdout, cmd.Stderr = logf, logf
		if err := cmd.Start(); err != nil {
			return err
		}
		procs = append(procs, cmd)
		return nil
	}
	for i := 0; i < nWorkers; i++ {
		if err := startWorker(i); err != nil {
			return nil, err
		}
	}
	defer func() {
		for _, p := range procs {
			_ = p.Process.Kill()
			_, _ = p.Process.Wait()
		}
	}()
	time.Sleep(300 * time.Millisecond) // let workers connect and LISTEN

	// Enqueue (with duplicate enqueues to exercise the idempotency key).
	enqueueDone := make(chan error, 1)
	var enqueued atomic.Int64
	go func() {
		epool, err := connect(ctx, 2)
		if err != nil {
			enqueueDone <- err
			return
		}
		defer epool.Close()
		order := make([]int, 0, nJobs+int(float64(nJobs)*dupFrac))
		for i := 0; i < nJobs; i++ {
			order = append(order, i)
			if rng.Float64() < dupFrac {
				order = append(order, i)
			}
		}
		res.EnqueueAttempts = len(order)
		batch := 200
		if rate > 0 {
			batch = max(1, rate/50) // 20 ms ticks
		}
		t0 := time.Now()
		for off := 0; off < len(order); off += batch {
			end := min(off+batch, len(order))
			b := &pgx.Batch{}
			for _, i := range order[off:end] {
				pj, _ := json.Marshal(payloads[i])
				b.Queue(`INSERT INTO jobs.job(queue, idempotency_key, payload) VALUES ($1,$2,$3)
				         ON CONFLICT (queue, idempotency_key) DO NOTHING`, queueName, "job-"+strconv.Itoa(i), pj)
			}
			if notify {
				b.Queue(`SELECT pg_notify($1, $2)`, notifyChannel, queueName)
			}
			for { // retry the batch across a DB restart; ON CONFLICT keeps it idempotent
				if err = epool.SendBatch(ctx, b).Close(); err == nil {
					break
				}
				time.Sleep(200 * time.Millisecond)
			}
			enqueued.Add(int64(end - off))
			if rate > 0 {
				due := t0.Add(time.Duration(float64(end) / float64(rate) * float64(time.Second)))
				time.Sleep(time.Until(due))
			}
		}
		enqueueDone <- nil
	}()

	// Monitor progress and inject the scenario's fault once.
	mon, err := connect(ctx, 1)
	if err != nil {
		return nil, err
	}
	defer func() { mon.Close() }()
	expectedTerminal := res.ExpectedDone + res.ExpectedDead
	eventFired := scenario == "steady"
	deadline := time.Now().Add(timeout)
	enqDone := false
	for {
		if !enqDone {
			select {
			case err := <-enqueueDone:
				if err != nil {
					return nil, err
				}
				enqDone = true
			default:
			}
		}
		var terminal int
		err := mon.QueryRow(ctx, `SELECT count(*) FROM jobs.job WHERE status IN ('done','dead')`).Scan(&terminal)
		if err == nil {
			if enqDone && terminal >= expectedTerminal {
				break
			}
			donePct := float64(terminal) / float64(expectedTerminal)
			if !eventFired && donePct >= 0.3 {
				eventFired = true
				res.EventAtDonePct = round3(donePct * 100)
				switch scenario {
				case "worker-crash":
					_ = procs[0].Process.Kill() // TerminateProcess: no cleanup, leases held
					res.Event = "killed worker w0"
				case "db-restart":
					out, kerr := docker("kill", "-s", "KILL", containerName)
					if kerr != nil {
						return nil, fmt.Errorf("docker kill: %v %s", kerr, out)
					}
					if out, serr := docker("start", containerName); serr != nil {
						return nil, fmt.Errorf("docker start: %v %s", serr, out)
					}
					if err := waitForDB(ctx, 120*time.Second); err != nil {
						return nil, err
					}
					mon.Close()
					if mon, err = connect(ctx, 1); err != nil {
						return nil, err
					}
					res.Event = "SIGKILL postgres container + start (crash recovery)"
				}
			}
		}
		if time.Now().After(deadline) {
			res.TimedOut = true
			break
		}
		time.Sleep(100 * time.Millisecond)
	}

	// Verify.
	q := func(sql string, dst *int) error { return mon.QueryRow(ctx, sql).Scan(dst) }
	checks := []struct {
		sql string
		dst *int
	}{
		{`SELECT count(*) FROM jobs.job`, &res.JobRows},
		{`SELECT count(*) FROM jobs.job WHERE status = 'done'`, &res.Done},
		{`SELECT count(*) FROM jobs.job WHERE status = 'dead'`, &res.Dead},
		{`SELECT count(*) FROM jobs.dead_letter`, &res.DeadLetterRows},
		{`SELECT count(*) FROM jobs.job WHERE status NOT IN ('done','dead')`, &res.NotTerminal},
		{`SELECT count(DISTINCT job_id) FROM jobs.effect`, &res.EffectJobs},
		{`SELECT count(*) FROM (SELECT job_id FROM jobs.effect GROUP BY job_id HAVING count(*) > 1) d`, &res.EffectDupJobs},
		{`SELECT count(DISTINCT e.job_id) FROM jobs.effect e JOIN jobs.job j ON j.id = e.job_id WHERE j.status <> 'done'`, &res.EffectOnNotDone},
		{`SELECT count(*) FROM (SELECT job_id FROM jobs.external_effect GROUP BY job_id HAVING count(*) > 1) d`, &res.ExtDupJobs},
		{`SELECT coalesce(sum(c - 1), 0)::int FROM (SELECT count(*) c FROM jobs.external_effect GROUP BY job_id) d`, &res.ExtDupRows},
		{`SELECT coalesce(sum(attempts), 0)::int FROM jobs.job`, &res.TotalAttempts},
	}
	for _, c := range checks {
		if err := q(c.sql, c.dst); err != nil {
			return nil, err
		}
	}
	var doneWithoutEffect int
	if err := q(`SELECT count(*) FROM jobs.job j WHERE j.status = 'done' AND NOT EXISTS (SELECT 1 FROM jobs.effect e WHERE e.job_id = j.id)`, &doneWithoutEffect); err != nil {
		return nil, err
	}
	res.LostEffects = (res.ExpectedDone - res.EffectJobs) + doneWithoutEffect

	var first, last time.Time
	if err := mon.QueryRow(ctx, `SELECT min(created_at), max(finished_at) FROM jobs.job`).Scan(&first, &last); err != nil {
		return nil, err
	}
	res.DrainSeconds = round3(last.Sub(first).Seconds())
	if res.DrainSeconds > 0 {
		res.ThroughputPerS = round3(float64(res.Done+res.Dead) / res.DrainSeconds)
	}
	rows, err := mon.Query(ctx, `
		SELECT id, attempts, extract(epoch FROM finished_at - created_at) * 1000,
		       extract(epoch FROM finished_at - started_at) * 1000
		FROM jobs.job WHERE status = 'done' ORDER BY id`)
	if err != nil {
		return nil, err
	}
	var e2e, svc []float64
	var csvRows [][]string
	for rows.Next() {
		var id int64
		var att int
		var a, b float64
		if err := rows.Scan(&id, &att, &a, &b); err != nil {
			return nil, err
		}
		e2e = append(e2e, a)
		svc = append(svc, b)
		if rate > 0 {
			csvRows = append(csvRows, []string{strconv.FormatInt(id, 10), strconv.Itoa(att),
				strconv.FormatFloat(round3(a), 'f', -1, 64), strconv.FormatFloat(round3(b), 'f', -1, 64)})
		}
	}
	rows.Close()
	res.EndToEnd = percentiles(e2e)
	res.Service = percentiles(svc)
	if rate > 0 {
		if err := writeCSV(filepath.Join(rawDir, fmt.Sprintf("queue-%s-run%d-jobs.csv", name, run)),
			[]string{"job_id", "attempts", "end_to_end_ms", "service_ms"}, csvRows); err != nil {
			return nil, err
		}
	}
	res.Pass = !res.TimedOut && res.JobRows == nJobs && res.Done == res.ExpectedDone && res.Dead == res.ExpectedDead &&
		res.DeadLetterRows == res.Dead && res.NotTerminal == 0 && res.EffectDupJobs == 0 && res.EffectOnNotDone == 0 &&
		res.LostEffects == 0
	return res, nil
}
