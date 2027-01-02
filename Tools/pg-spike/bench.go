package main

import (
	"context"
	"fmt"
	"os/exec"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgxpool"
	"github.com/pgvector/pgvector-go"
	pgxvec "github.com/pgvector/pgvector-go/pgx"
)

// cmdBench: <queries> <out.csv> <mode> <param> <runs> <concs> <k> <every>
// Runs every <every>-th query of the set, at each concurrency, <runs> times; each request
// returns id, instrument, diagram and score for k rows (the C# side returns metadata too).
func cmdBench(a []string) {
	queriesPath, outCsv, mode := a[0], a[1], a[2]
	param, _ := strconv.Atoi(a[3])
	runs, _ := strconv.Atoi(a[4])
	var concs []int
	for _, c := range strings.Split(a[5], ",") {
		v, _ := strconv.Atoi(c)
		concs = append(concs, v)
	}
	k, _ := strconv.Atoi(a[6])
	every, _ := strconv.Atoi(a[7])
	all, err := readJSONL[Query](queriesPath)
	must(err)
	var qs []Query
	for i, q := range all {
		if i%every == 0 {
			qs = append(qs, q)
		}
	}
	ctx := context.Background()
	maxC := 0
	for _, c := range concs {
		maxC = max(maxC, c)
	}
	cfg, err := pgxpool.ParseConfig(dsn())
	must(err)
	cfg.MaxConns, cfg.MinConns = int32(maxC), int32(maxC)
	settings := sessionSQL(mode, param)
	cfg.AfterConnect = func(ctx context.Context, c *pgx.Conn) error {
		if err := pgxvec.RegisterTypes(ctx, c); err != nil {
			return err
		}
		for _, s := range settings {
			if _, err := c.Exec(ctx, s); err != nil {
				return err
			}
		}
		return nil
	}
	p, err := pgxpool.NewWithConfig(ctx, cfg)
	must(err)
	defer p.Close()

	vecs := make([]pgvector.Vector, len(qs))
	sqls := make([]string, len(qs))
	for i, q := range qs {
		vecs[i] = pgvector.NewVector(q.F32())
		sqls[i] = knnSQL(mode, q.Instrument, k)
	}
	one := func(i int) error {
		rows, err := p.Query(ctx, sqls[i], vecs[i])
		if err != nil {
			return err
		}
		n := 0
		for rows.Next() {
			var id int64
			var instr, diag string
			var s float64
			if err := rows.Scan(&id, &instr, &diag, &s); err != nil {
				return err
			}
			n++
		}
		rows.Close()
		if n == 0 {
			return fmt.Errorf("query %d returned no rows", i)
		}
		return rows.Err()
	}
	// warm-up (not recorded): one pass at concurrency 1 over the first 50 queries
	for i := 0; i < min(50, len(qs)); i++ {
		must(one(i))
	}

	out, err := newCSVAppend(outCsv, "engine", "run", "conc", "query", "instrument", "latency_us", "wall_ms")
	must(err)
	engine := fmt.Sprintf("pg-%s-%d", mode, param)
	for _, conc := range concs {
		for run := 1; run <= runs; run++ {
			lat := make([]float64, len(qs))
			var next int64 = -1
			var wg sync.WaitGroup
			var firstErr atomic.Value
			t0 := time.Now()
			for w := 0; w < conc; w++ {
				wg.Add(1)
				go func() {
					defer wg.Done()
					for {
						i := int(atomic.AddInt64(&next, 1))
						if i >= len(qs) {
							return
						}
						s := clockUs()
						if err := one(i); err != nil {
							firstErr.CompareAndSwap(nil, err)
						}
						lat[i] = clockUs() - s
					}
				}()
			}
			wg.Wait()
			wall := time.Since(t0)
			if e := firstErr.Load(); e != nil {
				must(e.(error))
			}
			for i, q := range qs {
				out.row(engine, run, conc, q.ID, q.Instrument, strconv.FormatFloat(lat[i], 'f', 1, 64),
					strconv.FormatFloat(float64(wall.Microseconds())/1000, 'f', 1, 64))
			}
			fmt.Printf("%s conc=%d run=%d qps=%.1f p50=%.0fus p95=%.0fus p99=%.0fus\n", engine, conc, run,
				float64(len(qs))/wall.Seconds(), percentile(lat, .5), percentile(lat, .95), percentile(lat, .99))
		}
	}
	must(out.close())
}

// cmdRestart: docker restart the container <reps> times; record time to first accepted
// connection and the latency of the first two queries (HNSW if present, else exact).
func cmdRestart(outCsv, repsStr, queriesPath string) {
	reps, _ := strconv.Atoi(repsStr)
	qs, err := readJSONL[Query](queriesPath)
	must(err)
	out, err := newCSVAppend(outCsv, "engine", "rep", "restart_cmd_ms", "ready_ms", "first_query_ms", "second_query_ms", "plan_mode")
	must(err)
	ctx := context.Background()
	for r := 1; r <= reps; r++ {
		t0 := time.Now()
		cmd := exec.Command("docker", "restart", "ga-pg-spike")
		if b, err := cmd.CombinedOutput(); err != nil {
			must(fmt.Errorf("docker restart: %v %s", err, b))
		}
		restartMs := float64(time.Since(t0).Microseconds()) / 1000
		var conn *pgx.Conn
		for {
			c, err := connect(ctx)
			if err == nil {
				if _, err = c.Exec(ctx, "SELECT 1"); err == nil {
					conn = c
					break
				}
				c.Close(ctx)
			}
			time.Sleep(20 * time.Millisecond)
		}
		readyMs := float64(time.Since(t0).Microseconds()) / 1000
		var hasHnsw bool
		must(conn.QueryRow(ctx, "SELECT EXISTS (SELECT 1 FROM pg_class WHERE relname = 'voicing_hnsw')").Scan(&hasHnsw))
		mode := "exact"
		if hasHnsw {
			mode = "hnsw"
			_, err = conn.Exec(ctx, "SET hnsw.ef_search = 100")
			must(err)
		} else {
			for _, s := range sessionSQL("exact", 0) {
				_, err = conn.Exec(ctx, s)
				must(err)
			}
		}
		lat := func(q Query) float64 {
			s := clockUs()
			_, err := runKnn(ctx, conn, mode, q, 10)
			must(err)
			return (clockUs() - s) / 1000
		}
		f1 := lat(qs[0])
		f2 := lat(qs[1])
		conn.Close(ctx)
		out.row("pg", r, restartMs, readyMs, f1, f2, mode)
		fmt.Printf("restart %d: restart_cmd=%.0fms ready=%.0fms first=%.1fms second=%.1fms (%s)\n", r, restartMs, readyMs, f1, f2, mode)
	}
	must(out.close())
}
