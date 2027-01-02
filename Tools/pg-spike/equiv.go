package main

import (
	"context"
	"encoding/json"
	"fmt"
	"math"
	"math/rand/v2"
	"os"
	"path/filepath"

	"github.com/pgvector/pgvector-go"
)

// Truth is one line of truth_top50.jsonl / truth_pool4096.jsonl (C# SearchInternal output).
type Truth struct {
	ID         string    `json:"id"`
	Instrument string    `json:"instrument"`
	IDs        []string  `json:"ids"`
	Scores     []float32 `json:"scores"`
}

// keyIndex maps instrument|diagram to OPTK row ids (diagrams are unique per instrument; verify reports duplicates).
func keyIndex(o *Optk) map[string]int64 {
	m := make(map[string]int64, o.Count)
	for i := int64(0); i < o.Count; i++ {
		meta, err := o.Meta(i)
		must(err)
		k := rowKey(meta.Instrument, meta.Diagram)
		if _, ok := m[k]; !ok {
			m[k] = i
		}
	}
	return m
}

// cmdEquiv checks that pgvector's negative inner product on the stored compact vectors is
// WeightedPartitionCosine: (A) 1,000 random query/row pairs against a float64
// per-partition-cosine reference, (B) every C# top-50 (query,row) pair against the C#
// TensorPrimitives.Dot score.
func cmdEquiv(index, queriesPath, truthPath, outDir string) {
	ctx := context.Background()
	o, err := OpenOptk(index)
	must(err)
	qs, err := readJSONL[Query](queriesPath)
	must(err)
	truths, err := readJSONL[Truth](truthPath)
	must(err)
	conn, err := connect(ctx)
	must(err)
	defer conn.Close(ctx)

	// (A) random pairs
	rng := rand.New(rand.NewPCG(7, 7))
	a, err := newCSV(filepath.Join(outDir, "equiv_random_pairs.csv"),
		"query", "row", "wpc_f64", "dot_f64", "pg_ip", "abs_wpc_minus_pg", "abs_wpc_minus_dot")
	must(err)
	var maxWP, maxWD float64
	const pairs = 1000
	for k := 0; k < pairs; k++ {
		q := qs[rng.IntN(len(qs))]
		row := rng.Int64N(o.Count)
		qv := q.F32()
		v := o.Vec(row)
		wpc := WeightedPartitionCosine(qv, v)
		dot := Dot64(qv, v)
		var pg float64
		must(conn.QueryRow(ctx,
			"SELECT -(embedding <#> $1) FROM voicing WHERE instrument=$2 AND id=$3",
			pgvector.NewVector(qv), o.InstrumentOf(row), row).Scan(&pg))
		d1, d2 := math.Abs(wpc-pg), math.Abs(wpc-dot)
		maxWP, maxWD = math.Max(maxWP, d1), math.Max(maxWD, d2)
		a.row(q.ID, row, wpc, dot, pg, d1, d2)
	}
	must(a.close())

	// (B) all C# top-50 pairs
	keys := keyIndex(o)
	qByID := map[string]Query{}
	for _, q := range qs {
		qByID[q.ID] = q
	}
	b, err := newCSV(filepath.Join(outDir, "equiv_truth_pairs.csv"),
		"query", "rank", "row", "csharp_f32", "pg_ip", "abs_diff", "bit_equal_as_f32")
	must(err)
	var maxCP float64
	nPairs, nBitEq := 0, 0
	for _, t := range truths {
		q := qByID[t.ID]
		ids := make([]int64, len(t.IDs))
		for r, key := range t.IDs {
			ids[r] = keys[key]
		}
		rows, err := conn.Query(ctx, "SELECT id, -(embedding <#> $1) FROM voicing WHERE id = ANY($2)",
			pgvector.NewVector(q.F32()), ids)
		must(err)
		got := map[int64]float64{}
		for rows.Next() {
			var id int64
			var s float64
			must(rows.Scan(&id, &s))
			got[id] = s
		}
		must(rows.Err())
		for r, id := range ids {
			cs := float64(t.Scores[r])
			pg := got[id]
			d := math.Abs(cs - pg)
			maxCP = math.Max(maxCP, d)
			eq := float32(pg) == t.Scores[r]
			if eq {
				nBitEq++
			}
			nPairs++
			b.row(t.ID, r+1, id, cs, pg, d, eq)
		}
	}
	must(b.close())

	sum := map[string]any{
		"random_pairs":                     pairs,
		"max_abs_wpc_f64_minus_pg":         maxWP,
		"max_abs_wpc_f64_minus_dot_f64":    maxWD,
		"truth_pairs":                      nPairs,
		"max_abs_csharp_minus_pg":          maxCP,
		"truth_pairs_bit_equal_as_float32": nBitEq,
		"float32_epsilon":                  math.Nextafter32(1, 2) - 1,
	}
	js, _ := json.MarshalIndent(sum, "", "  ")
	must(os.WriteFile(filepath.Join(outDir, "equiv_summary.json"), js, 0o644))
	fmt.Println(string(js))
}
