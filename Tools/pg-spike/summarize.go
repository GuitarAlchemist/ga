package main

import (
	"encoding/csv"
	"fmt"
	"math"
	"os"
	"sort"
	"strconv"
)

// cmdSummarize pools the per-query latencies of bench CSVs (C# and PostgreSQL share the
// format) into p50/p95/p99 per engine x concurrency, plus mean/min/max throughput over runs.
func cmdSummarize(out string, inputs []string) {
	type key struct {
		Engine string
		Conc   int
	}
	type agg struct {
		lat  []float64
		wall map[int]float64
		n    map[int]int
	}
	aggs := map[key]*agg{}
	var order []key
	for _, in := range inputs {
		f, err := os.Open(in)
		must(err)
		r := csv.NewReader(f)
		recs, err := r.ReadAll()
		must(err)
		f.Close()
		for _, rec := range recs[1:] {
			conc, _ := strconv.Atoi(rec[2])
			run, _ := strconv.Atoi(rec[1])
			k := key{rec[0], conc}
			a := aggs[k]
			if a == nil {
				a = &agg{wall: map[int]float64{}, n: map[int]int{}}
				aggs[k] = a
				order = append(order, k)
			}
			us, _ := strconv.ParseFloat(rec[5], 64)
			wall, _ := strconv.ParseFloat(rec[6], 64)
			a.lat = append(a.lat, us/1000)
			a.wall[run] = wall
			a.n[run]++
		}
	}
	o, err := newCSV(out, "engine", "conc", "requests", "runs", "p50_ms", "p95_ms", "p99_ms", "max_ms",
		"qps_mean", "qps_min", "qps_max")
	must(err)
	sort.SliceStable(order, func(i, j int) bool {
		if order[i].Engine != order[j].Engine {
			return order[i].Engine < order[j].Engine
		}
		return order[i].Conc < order[j].Conc
	})
	for _, k := range order {
		a := aggs[k]
		var qs []float64
		for run, w := range a.wall {
			qs = append(qs, float64(a.n[run])/(w/1000))
		}
		mean, lo, hi := 0.0, math.Inf(1), math.Inf(-1)
		for _, q := range qs {
			mean += q / float64(len(qs))
			lo, hi = math.Min(lo, q), math.Max(hi, q)
		}
		o.row(k.Engine, k.Conc, len(a.lat), len(qs), r2(percentile(a.lat, .5)), r2(percentile(a.lat, .95)),
			r2(percentile(a.lat, .99)), r2(percentile(a.lat, 1)), r2(mean), r2(lo), r2(hi))
		fmt.Printf("%-16s conc=%-3d p50=%7.2fms p95=%7.2fms p99=%7.2fms qps=%7.1f [%7.1f..%7.1f]\n", k.Engine, k.Conc,
			percentile(a.lat, .5), percentile(a.lat, .95), percentile(a.lat, .99), mean, lo, hi)
	}
	must(o.close())
}

func r2(x float64) float64 { return math.Round(x*100) / 100 }
