package main

import (
	"context"
	"fmt"
	"math"
	"path/filepath"
	"sort"
	"strconv"
	"strings"

	"github.com/jackc/pgx/v5"
	"github.com/pgvector/pgvector-go"
)

// sessionSQL returns the per-session settings for a retrieval mode.
//
//	exact:   no index scans, so the planner runs the parallel seq scan + top-N sort.
//	hnsw:    ef_search=param; strict_order iterative scan so LIMIT > ef_search still fills.
//	ivfflat: probes=param; relaxed_order iterative scan (the only mode ivfflat offers).
func sessionSQL(mode string, param int) []string {
	switch mode {
	case "exact":
		return []string{"SET enable_indexscan = off", "SET enable_bitmapscan = off"}
	case "hnsw":
		return []string{fmt.Sprintf("SET hnsw.ef_search = %d", param), "SET hnsw.iterative_scan = strict_order"}
	case "ivfflat":
		return []string{fmt.Sprintf("SET ivfflat.probes = %d", param), "SET ivfflat.iterative_scan = relaxed_order"}
	}
	panic("mode " + mode)
}

// knnSQL: exact mode orders by (score, id) in SQL — the C# tie-break; ANN modes order by
// distance only (an index can't supply the secondary key) and are re-sorted client-side.
func knnSQL(mode, instr string, k int) string {
	order := " ORDER BY embedding <#> $1"
	if mode == "exact" {
		order += ", id"
	}
	return "SELECT id, instrument, diagram, -(embedding <#> $1) AS s FROM voicing" +
		instrumentWhere(instr) + order + " LIMIT " + strconv.Itoa(k)
}

type hit struct {
	ID    int64
	Key   string
	Score float32
}

func runKnn(ctx context.Context, conn *pgx.Conn, mode string, q Query, k int) ([]hit, error) {
	rows, err := conn.Query(ctx, knnSQL(mode, q.Instrument, k), pgvector.NewVector(q.F32()))
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	var out []hit
	for rows.Next() {
		var h hit
		var instr, diag string
		var s float64
		if err := rows.Scan(&h.ID, &instr, &diag, &s); err != nil {
			return nil, err
		}
		h.Key, h.Score = rowKey(instr, diag), float32(s)
		out = append(out, h)
	}
	if mode != "exact" {
		sort.SliceStable(out, func(a, b int) bool {
			if out[a].Score != out[b].Score {
				return out[a].Score > out[b].Score
			}
			return out[a].ID < out[b].ID
		})
	}
	return out, rows.Err()
}

type cmp struct {
	Recall   float64
	Ordered  bool // identical keys in identical order
	SetEq    bool
	TiesOnly bool // set differs only by rows tied (±1e-6) with the K-th true score
	ScoreEq  bool // rank-by-rank scores equal within 1e-6: same ranking up to float32 summation noise
}

func compareTopK(t Truth, got []hit, k int) cmp {
	if k > len(t.IDs) {
		k = len(t.IDs)
	}
	truthSet := map[string]bool{}
	for _, key := range t.IDs[:k] {
		truthSet[key] = true
	}
	n := k
	if len(got) < n {
		n = len(got)
	}
	inter, ordered := 0, len(got) >= k
	gotSet := map[string]bool{}
	for i := 0; i < n; i++ {
		gotSet[got[i].Key] = true
		if truthSet[got[i].Key] {
			inter++
		}
		if got[i].Key != t.IDs[i] {
			ordered = false
		}
	}
	c := cmp{Recall: float64(inter) / float64(k), Ordered: ordered, SetEq: inter == k, ScoreEq: len(got) >= k}
	for i := 0; c.ScoreEq && i < k; i++ {
		c.ScoreEq = math.Abs(float64(got[i].Score)-float64(t.Scores[i])) <= 1e-6
	}
	if !c.SetEq {
		kth := float64(t.Scores[k-1])
		c.TiesOnly = len(got) >= k
		for i := 0; i < n; i++ {
			if !truthSet[got[i].Key] && math.Abs(float64(got[i].Score)-kth) > 1e-6 {
				c.TiesOnly = false
			}
		}
		for i, key := range t.IDs[:k] {
			if !gotSet[key] && math.Abs(float64(t.Scores[i])-kth) > 1e-6 {
				c.TiesOnly = false
			}
		}
	}
	return c
}

func b2i(b bool) int {
	if b {
		return 1
	}
	return 0
}

// cmdRecall: <queries> <truthDir> <outDir> <mode> <params> [pool]
func cmdRecall(args []string) {
	queriesPath, truthDir, outDir, mode := args[0], args[1], args[2], args[3]
	params := []int{0}
	if len(args) > 4 && args[4] != "-" {
		params = nil
		for _, p := range strings.Split(args[4], ",") {
			v, _ := strconv.Atoi(p)
			params = append(params, v)
		}
	}
	withPool := len(args) > 5 && args[5] == "pool"
	ctx := context.Background()
	qs, err := readJSONL[Query](queriesPath)
	must(err)
	top, err := readJSONL[Truth](filepath.Join(truthDir, "truth_top50.jsonl"))
	must(err)
	topBy := map[string]Truth{}
	for _, t := range top {
		topBy[t.ID] = t
	}
	poolBy := map[string]Truth{}
	if withPool {
		pt, err := readJSONL[Truth](filepath.Join(truthDir, "truth_pool4096.jsonl"))
		must(err)
		for _, t := range pt {
			poolBy[t.ID] = t
		}
	}
	summary, err := newCSVAppend(filepath.Join(outDir, "recall_summary.csv"),
		"mode", "param", "subset", "queries", "recall_at_10", "recall_at_50", "exact_order_10", "exact_order_50",
		"set_equal_10", "set_equal_50", "diff_only_ties_10", "diff_only_ties_50", "score_profile_equal_10", "score_profile_equal_50", "p50_ms", "p95_ms")
	must(err)
	poolSum, err := newCSVAppend(filepath.Join(outDir, "pool4096_summary.csv"),
		"mode", "param", "subset", "queries", "recall_at_4096", "exact_order_4096", "set_equal_4096", "diff_only_ties_4096", "score_profile_equal_4096", "min_rows_returned", "p50_ms", "p95_ms")
	must(err)

	for _, p := range params {
		conn, err := connect(ctx)
		must(err)
		for _, s := range sessionSQL(mode, p) {
			_, err := conn.Exec(ctx, s)
			must(err)
		}
		per, err := newCSV(filepath.Join(outDir, fmt.Sprintf("recall_%s_%d.csv", mode, p)),
			"query", "kind", "instrument", "recall_at_10", "recall_at_50", "exact_order_10", "exact_order_50",
			"set_equal_10", "set_equal_50", "diff_only_ties_10", "diff_only_ties_50", "score_profile_equal_10", "score_profile_equal_50", "latency_ms")
		must(err)
		agg := map[string]*recAgg{}
		for _, q := range qs {
			t0 := clockUs()
			got, err := runKnn(ctx, conn, mode, q, 50)
			must(err)
			ms := (clockUs() - t0) / 1000
			t := topBy[q.ID]
			c10, c50 := compareTopK(t, got, 10), compareTopK(t, got, 50)
			per.row(q.ID, q.Kind, q.Instrument, c10.Recall, c50.Recall, b2i(c10.Ordered), b2i(c50.Ordered),
				b2i(c10.SetEq), b2i(c50.SetEq), b2i(c10.TiesOnly), b2i(c50.TiesOnly), b2i(c10.ScoreEq), b2i(c50.ScoreEq), ms)
			for _, sub := range subsets(q) {
				a := agg[sub]
				if a == nil {
					a = &recAgg{}
					agg[sub] = a
				}
				a.add(c10, c50, ms)
			}
		}
		must(per.close())
		for _, sub := range subsetOrder {
			if a := agg[sub]; a != nil {
				summary.row(mode, p, sub, a.n, a.r10/a.nf(), a.r50/a.nf(), a.o10/a.nf(), a.o50/a.nf(),
					a.s10/a.nf(), a.s50/a.nf(), a.t10/a.nf(), a.t50/a.nf(), a.e10/a.nf(), a.e50/a.nf(), percentile(a.ms, .5), percentile(a.ms, .95))
			}
		}
		fmt.Printf("%s %d: all r@10=%.4f r@50=%.4f exact10=%.4f exact50=%.4f scoreprofile10=%.4f scoreprofile50=%.4f\n", mode, p,
			agg["all"].r10/agg["all"].nf(), agg["all"].r50/agg["all"].nf(), agg["all"].o10/agg["all"].nf(), agg["all"].o50/agg["all"].nf(),
			agg["all"].e10/agg["all"].nf(), agg["all"].e50/agg["all"].nf())

		if withPool {
			pp, err := newCSV(filepath.Join(outDir, fmt.Sprintf("pool4096_%s_%d.csv", mode, p)),
				"query", "instrument", "rows_returned", "recall_at_4096", "exact_order_4096", "set_equal_4096", "diff_only_ties_4096", "score_profile_equal_4096", "latency_ms")
			must(err)
			pagg := map[string]*recAgg{}
			minRows := map[string]int{}
			for _, q := range qs {
				t, ok := poolBy[q.ID]
				if !ok {
					continue
				}
				t0 := clockUs()
				got, err := runKnn(ctx, conn, mode, q, 4096)
				must(err)
				ms := (clockUs() - t0) / 1000
				c := compareTopK(t, got, 4096)
				pp.row(q.ID, q.Instrument, len(got), c.Recall, b2i(c.Ordered), b2i(c.SetEq), b2i(c.TiesOnly), b2i(c.ScoreEq), ms)
				for _, sub := range []string{"all", scopeOf(q)} {
					a := pagg[sub]
					if a == nil {
						a = &recAgg{}
						pagg[sub] = a
						minRows[sub] = math.MaxInt
					}
					a.add(c, c, ms)
					if len(got) < minRows[sub] {
						minRows[sub] = len(got)
					}
				}
			}
			must(pp.close())
			for _, sub := range []string{"all", "unfiltered", "instrument"} {
				if a := pagg[sub]; a != nil {
					poolSum.row(mode, p, sub, a.n, a.r10/a.nf(), a.o10/a.nf(), a.s10/a.nf(), a.t10/a.nf(), a.e10/a.nf(), minRows[sub],
						percentile(a.ms, .5), percentile(a.ms, .95))
				}
			}
			fmt.Printf("  pool4096: recall=%.5f exact_order=%.4f scoreprofile=%.4f\n", pagg["all"].r10/pagg["all"].nf(), pagg["all"].o10/pagg["all"].nf(), pagg["all"].e10/pagg["all"].nf())
		}
		conn.Close(ctx)
	}
	must(summary.close())
	must(poolSum.close())
}

var subsetOrder = []string{"all", "unfiltered", "instrument", "voicing", "chord", "guitar", "bass", "ukulele"}

func scopeOf(q Query) string {
	if q.Instrument == "" {
		return "unfiltered"
	}
	return "instrument"
}

func subsets(q Query) []string {
	s := []string{"all", scopeOf(q), q.Kind}
	if q.Instrument != "" {
		s = append(s, q.Instrument)
	}
	return s
}

type recAgg struct {
	n                                      int
	r10, r50, o10, o50, s10, s50, t10, t50 float64
	e10, e50                               float64
	ms                                     []float64
}

func (a *recAgg) nf() float64 { return float64(a.n) }
func (a *recAgg) add(c10, c50 cmp, ms float64) {
	a.n++
	a.r10 += c10.Recall
	a.r50 += c50.Recall
	a.o10 += float64(b2i(c10.Ordered))
	a.o50 += float64(b2i(c50.Ordered))
	a.s10 += float64(b2i(c10.SetEq))
	a.s50 += float64(b2i(c50.SetEq))
	a.t10 += float64(b2i(c10.TiesOnly))
	a.t50 += float64(b2i(c50.TiesOnly))
	a.e10 += float64(b2i(c10.ScoreEq))
	a.e50 += float64(b2i(c50.ScoreEq))
	a.ms = append(a.ms, ms)
}
