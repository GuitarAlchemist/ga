package main

import (
	"context"
	"errors"
	"flag"
	"fmt"
	"math/rand/v2"
	"path/filepath"
	"strconv"
	"sync"
	"time"

	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgxpool"
)

const cacheSchemaSQL = `
DROP SCHEMA IF EXISTS cache CASCADE;
CREATE SCHEMA cache;
CREATE TABLE cache.entry_logged (
  key        text PRIMARY KEY,
  value      bytea NOT NULL,
  expires_at timestamptz NOT NULL
);
CREATE UNLOGGED TABLE cache.entry_unlogged (
  key        text PRIMARY KEY,
  value      bytea NOT NULL,
  expires_at timestamptz NOT NULL
);`

type cacheRun struct {
	Table        string  `json:"table"`
	Run          int     `json:"run"`
	Keys         int     `json:"keys"`
	Ops          int     `json:"ops"`
	Concurrency  int     `json:"concurrency"`
	ValueBytes   int     `json:"value_bytes"`
	ReadFraction float64 `json:"read_fraction"`
	Hits         int64   `json:"hits"`
	Misses       int64   `json:"misses"`
	OpsPerSec    float64 `json:"ops_per_sec"`
	WALBytes     int64   `json:"wal_bytes"`
	Get          pct     `json:"get_latency"`
	Set          pct     `json:"set_latency"`
}

func runCache(args []string) error {
	fs := flag.NewFlagSet("cache", flag.ExitOnError)
	keys := fs.Int("keys", 10000, "distinct keys")
	ops := fs.Int("ops", 100000, "operations per run")
	runs := fs.Int("runs", 5, "repetitions per table")
	conc := fs.Int("concurrency", 8, "concurrent clients")
	valueBytes := fs.Int("value-bytes", 1024, "value size")
	readFrac := fs.Float64("read-frac", 0.9, "fraction of operations that are reads (miss => set)")
	outDir := fs.String("out", "", "results directory")
	crash := fs.Bool("crash-test", true, "run the clean-restart and crash-restart truncation test")
	_ = fs.Parse(args)
	if *outDir == "" {
		return errors.New("-out is required")
	}
	ctx := context.Background()
	if err := waitForDB(ctx, 60*time.Second); err != nil {
		return err
	}
	pool, err := connect(ctx, int32(*conc+2))
	if err != nil {
		return err
	}
	if _, err := pool.Exec(ctx, cacheSchemaSQL); err != nil {
		pool.Close()
		return err
	}
	value := make([]byte, *valueBytes)
	for i := range value {
		value[i] = byte(i)
	}
	for r := 1; r <= *runs; r++ {
		for _, table := range []string{"entry_logged", "entry_unlogged"} { // interleaved to share drift
			if _, err := pool.Exec(ctx, "TRUNCATE cache."+table); err != nil {
				return err
			}
			res, err := cacheOnce(ctx, pool, table, r, *keys, *ops, *conc, value, *readFrac)
			if err != nil {
				return err
			}
			if err := appendJSONL(filepath.Join(*outDir, "cache-runs.jsonl"), res); err != nil {
				return err
			}
			fmt.Printf("%-15s run=%d %8.0f ops/s get p50=%.3f p99=%.3f set p50=%.3f p99=%.3f ms wal=%d B\n",
				table, r, res.OpsPerSec, res.Get.P50, res.Get.P99, res.Set.P50, res.Set.P99, res.WALBytes)
		}
	}
	pool.Close()
	if *crash {
		return cacheCrashTest(ctx, *keys, value, *outDir)
	}
	return nil
}

func cacheOnce(ctx context.Context, pool *pgxpool.Pool, table string, run, keys, ops, conc int, value []byte, readFrac float64) (*cacheRun, error) {
	res := &cacheRun{Table: table, Run: run, Keys: keys, Ops: ops, Concurrency: conc, ValueBytes: len(value), ReadFraction: readFrac}
	getSQL := "SELECT value FROM cache." + table + " WHERE key = $1 AND expires_at > now()"
	setSQL := "INSERT INTO cache." + table + "(key, value, expires_at) VALUES ($1, $2, now() + interval '5 minutes') " +
		"ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value, expires_at = EXCLUDED.expires_at"
	var walStart string
	if err := pool.QueryRow(ctx, "SELECT pg_current_wal_lsn()::text").Scan(&walStart); err != nil {
		return nil, err
	}
	var mu sync.Mutex
	var gets, sets []float64
	var hits, misses int64
	var wg sync.WaitGroup
	errCh := make(chan error, conc)
	per := ops / conc
	t0 := time.Now()
	for c := 0; c < conc; c++ {
		wg.Add(1)
		go func(c int) {
			defer wg.Done()
			rng := rand.New(rand.NewPCG(uint64(run*1000+c), 7))
			zipf := rand.NewZipf(rng, 1.1, 1, uint64(keys-1))
			lg := make([]float64, 0, per)
			ls := make([]float64, 0, per/5)
			var h, m int64
			for i := 0; i < per; i++ {
				key := "voicing-search:" + strconv.FormatUint(zipf.Uint64(), 10)
				if rng.Float64() < readFrac {
					s := hrNow()
					var v []byte
					err := pool.QueryRow(ctx, getSQL, key).Scan(&v)
					lg = append(lg, ms(hrSince(s)))
					if err == nil {
						h++
						continue
					}
					if !errors.Is(err, pgx.ErrNoRows) {
						errCh <- err
						return
					}
					m++
				}
				s := hrNow()
				if _, err := pool.Exec(ctx, setSQL, key, value); err != nil {
					errCh <- err
					return
				}
				ls = append(ls, ms(hrSince(s)))
			}
			mu.Lock()
			gets, sets = append(gets, lg...), append(sets, ls...)
			hits, misses = hits+h, misses+m
			mu.Unlock()
		}(c)
	}
	wg.Wait()
	elapsed := time.Since(t0)
	select {
	case err := <-errCh:
		return nil, err
	default:
	}
	if err := pool.QueryRow(ctx, "SELECT (pg_current_wal_lsn() - $1::pg_lsn)::bigint", walStart).Scan(&res.WALBytes); err != nil {
		return nil, err
	}
	res.Hits, res.Misses = hits, misses
	res.OpsPerSec = round3(float64(per*conc) / elapsed.Seconds())
	res.Get, res.Set = percentiles(gets), percentiles(sets)
	return res, nil
}

// cacheCrashTest shows that UNLOGGED data survives a clean shutdown but is
// truncated by crash recovery, while the logged table keeps every row.
func cacheCrashTest(ctx context.Context, keys int, value []byte, outDir string) error {
	count := func() (int, int, error) {
		if err := waitForDB(ctx, 120*time.Second); err != nil {
			return 0, 0, err
		}
		p, err := connect(ctx, 1)
		if err != nil {
			return 0, 0, err
		}
		defer p.Close()
		var a, b int
		err = p.QueryRow(ctx, "SELECT (SELECT count(*) FROM cache.entry_logged), (SELECT count(*) FROM cache.entry_unlogged)").Scan(&a, &b)
		return a, b, err
	}
	fill := func() error {
		p, err := connect(ctx, 1)
		if err != nil {
			return err
		}
		defer p.Close()
		for _, t := range []string{"entry_logged", "entry_unlogged"} {
			if _, err := p.Exec(ctx, "TRUNCATE cache."+t); err != nil {
				return err
			}
			if _, err := p.Exec(ctx, "INSERT INTO cache."+t+"(key, value, expires_at) "+
				"SELECT 'k' || g, $1, now() + interval '1 hour' FROM generate_series(1, $2) g", value, keys); err != nil {
				return err
			}
		}
		_, err = p.Exec(ctx, "CHECKPOINT")
		return err
	}
	type step struct {
		Step     string `json:"step"`
		Logged   int    `json:"logged_rows"`
		Unlogged int    `json:"unlogged_rows"`
	}
	var steps []step
	record := func(name string) error {
		a, b, err := count()
		if err != nil {
			return err
		}
		steps = append(steps, step{name, a, b})
		fmt.Printf("crash-test %-40s logged=%d unlogged=%d\n", name, a, b)
		return appendJSONL(filepath.Join(outDir, "cache-crash-test.jsonl"), steps[len(steps)-1])
	}
	if err := fill(); err != nil {
		return err
	}
	if err := record("after fill + CHECKPOINT"); err != nil {
		return err
	}
	if out, err := docker("restart", "-t", "30", containerName); err != nil {
		return fmt.Errorf("docker restart: %v %s", err, out)
	}
	if err := record("after clean restart (SIGTERM, fast shutdown)"); err != nil {
		return err
	}
	if out, err := docker("kill", "-s", "KILL", containerName); err != nil {
		return fmt.Errorf("docker kill: %v %s", err, out)
	}
	if out, err := docker("start", containerName); err != nil {
		return fmt.Errorf("docker start: %v %s", err, out)
	}
	return record("after crash (SIGKILL) + crash recovery")
}
