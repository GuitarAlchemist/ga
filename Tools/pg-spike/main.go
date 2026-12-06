// Command pgspike measures PostgreSQL + pgvector against the OPTK file index.
// See README.md in this directory for the full reproduction sequence.
package main

import (
	"fmt"
	"math/rand/v2"
	"os"
	"strconv"
)

func main() {
	if len(os.Args) < 2 {
		fmt.Fprintln(os.Stderr, "usage: pgspike <verify|load|verify-loaded|queries|equiv|recall|index|sizes|bench|fts|hybrid|summarize|restart> ...")
		os.Exit(2)
	}
	a := os.Args[2:]
	switch os.Args[1] {
	case "verify": // <index> <rows_cs.csv>
		cmdVerify(a[0], a[1])
	case "load": // <index> <rows_cs.csv> <out.csv>
		cmdLoad(a[0], a[1], a[2])
	case "verify-loaded": // <index> <sample>
		n, _ := strconv.Atoi(a[1])
		cmdVerifyLoaded(a[0], n)
	case "queries": // <index> <chord_queries.jsonl> <out queries.jsonl>
		cmdQueries(a[0], a[1], a[2])
	case "equiv": // <index> <queries.jsonl> <truth_top50.jsonl> <outDir>
		cmdEquiv(a[0], a[1], a[2], a[3])
	case "recall": // <queries.jsonl> <truthDir> <outDir> <exact|hnsw|ivfflat> <params|-> [pool]
		cmdRecall(a)
	case "index": // <btree|hnsw|ivfflat|fts|drop-hnsw|drop-ivfflat> <out.csv>
		cmdIndex(a[0], a[1])
	case "sizes": // <out.csv> <label>
		cmdSizes(a[0], a[1])
	case "bench": // <queries.jsonl> <out.csv> <mode> <param> <runs> <concs> <k> <every>
		cmdBench(a)
	case "fts": // <queries.jsonl> <truthDir> <outDir>
		cmdFts(a[0], a[1], a[2])
	case "hybrid": // <queries.jsonl> <truthDir> <outDir>
		cmdHybrid(a[0], a[1], a[2])
	case "summarize": // <out.csv> <bench.csv>...
		cmdSummarize(a[0], a[1:])
	case "restart": // <out.csv> <reps> <queries.jsonl>
		cmdRestart(a[0], a[1], a[2])
	default:
		fmt.Fprintln(os.Stderr, "unknown command", os.Args[1])
		os.Exit(2)
	}
}

// cmdQueries builds the fixed query set: 300 real voicing vectors (200 guitar, 50 bass,
// 50 ukulele, seed 42) plus the C#-encoded chord-symbol queries; every base query is
// emitted twice, unfiltered and with an instrument filter.
func cmdQueries(index, chordPath, out string) {
	o, err := OpenOptk(index)
	must(err)
	chords, err := readJSONL[Query](chordPath)
	must(err)
	rng := rand.New(rand.NewPCG(42, 42))
	var qs []Query
	quota := []int{200, 50, 50}
	n := 0
	for k, r := range o.Ranges {
		seen := map[int64]bool{}
		for len(seen) < quota[k] {
			id := r[0] + rng.Int64N(r[1])
			if seen[id] {
				continue
			}
			seen[id] = true
			v := o.Vec(id)
			vec := make([]float64, len(v))
			for j, x := range v {
				vec[j] = float64(x)
			}
			for _, instr := range []string{"", InstrumentNames[k]} {
				qs = append(qs, Query{ID: fmt.Sprintf("v%03d%s", n, suffix(instr)), Kind: "voicing", Instrument: instr, Vec: vec})
			}
			n++
		}
	}
	for i, c := range chords {
		for _, instr := range []string{"", InstrumentNames[i%3]} {
			q := c
			q.Instrument = instr
			q.ID = c.ID + suffix(instr)
			qs = append(qs, q)
		}
	}
	must(writeJSONL(out, qs))
	fmt.Printf("queries: %d (voicing base %d, chord base %d, each unfiltered + instrument)\n", len(qs), n, len(chords))
}

func suffix(instr string) string {
	if instr == "" {
		return "-all"
	}
	return "-" + instr
}
