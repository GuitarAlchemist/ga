package main

import (
	"context"
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"sort"
	"strings"

	"github.com/jackc/pgx/v5"
	"github.com/pgvector/pgvector-go"
)

var ftsConfigs = []struct{ Name, Vec, Query string }{
	{"simple", "to_tsvector('simple', $1)", "plainto_tsquery('simple', $1)"},
	{"english", "to_tsvector('english', $1)", "plainto_tsquery('english', $1)"},
	{"french", "to_tsvector('french', $1)", "plainto_tsquery('french', $1)"},
	{"simple_unaccent", "to_tsvector('simple', unaccent($1))", "plainto_tsquery('simple', unaccent($1))"},
	{"french_unaccent", "to_tsvector('french', unaccent($1))", "plainto_tsquery('french', unaccent($1))"},
}

var tokenProbes = []string{
	"Cmaj7", "CM7", "Cm7", "C#m7b5", "Cm7b5", "Dbmaj7", "C#maj7", "C/E", "Am7/G", "C7(#9)", "C7#9", "C7b9",
	"C6/9", "Bb7", "B7", "F#m", "Fm", "Cmaj7(shell)/B", "C + E (Major 3rd)", "Cø7", "C°7", "CΔ7",
	"drop 2", "Drop-2", "drop2", "Bossa", "bossa nova", "accord de do majeur", "septième", "septieme",
	"Septième majeure", "fa dièse mineur", "demi-diminué",
}

func cmdFts(queriesPath, truthDir, outDir string) {
	ctx := context.Background()
	conn, err := connect(ctx)
	must(err)
	defer conn.Close(ctx)
	qs, err := readJSONL[Query](queriesPath)
	must(err)
	var chords []Query
	for _, q := range qs {
		if q.Kind == "chord" && q.Instrument == "" {
			chords = append(chords, q)
		}
	}
	summary := map[string]any{}

	// 1. Tokenization of symbols, real index names and FR/EN terms.
	probes := append([]string{}, tokenProbes...)
	rows, err := conn.Query(ctx, `SELECT quality_inferred FROM (
	    SELECT DISTINCT quality_inferred FROM voicing WHERE quality_inferred ~ '[#/(]' ) d ORDER BY 1 LIMIT 12`)
	must(err)
	for rows.Next() {
		var s string
		must(rows.Scan(&s))
		probes = append(probes, s)
	}
	must(rows.Err())
	tok, err := newCSV(filepath.Join(outDir, "fts_tokenization.csv"), "probe", "config", "tsvector", "tsquery")
	must(err)
	for _, p := range probes {
		for _, c := range ftsConfigs {
			var v, q string
			must(conn.QueryRow(ctx, "SELECT "+c.Vec+"::text, "+c.Query+"::text", p).Scan(&v, &q))
			tok.row(p, c.Name, v, q)
		}
	}
	must(tok.close())

	// 2. Symbol collisions: distinct chord meanings (C# ParseChordName root+quality) that map to one tsquery.
	groups := map[string][]Query{}
	for _, q := range chords {
		var tq string
		must(conn.QueryRow(ctx, "SELECT plainto_tsquery('simple', $1)::text", *q.Symbol).Scan(&tq))
		groups[tq] = append(groups[tq], q)
	}
	col, err := newCSV(filepath.Join(outDir, "fts_symbol_collisions.csv"), "tsquery", "symbols", "distinct_meanings")
	must(err)
	keys := make([]string, 0, len(groups))
	for k := range groups {
		keys = append(keys, k)
	}
	sort.Strings(keys)
	collided := 0
	for _, k := range keys {
		g := groups[k]
		means := map[string]bool{}
		var syms []string
		for _, q := range g {
			means[fmt.Sprintf("%d|%s", *q.RootPc, *q.Quality)] = true
			syms = append(syms, *q.Symbol)
		}
		if len(means) > 1 {
			collided += len(g)
		}
		col.row(k, strings.Join(syms, " "), len(means))
	}
	must(col.close())
	summary["symbols"] = len(chords)
	summary["distinct_simple_tsqueries"] = len(groups)
	summary["symbols_in_colliding_groups"] = collided

	// 3. Corpus precision/recall of FTS against the C# chord-symbol match (root pc + normalized quality).
	prec, err := newCSV(filepath.Join(outDir, "fts_corpus_precision.csv"),
		"symbol", "tsquery_kind", "exact_matches", "fts_matches", "intersection", "precision", "recall")
	must(err)
	for _, kind := range []string{"plainto_tsquery", "phraseto_tsquery"} {
		var sumP, sumR float64
		var tI, tF, tE int64
		nP := 0
		for _, q := range chords {
			var e, f, i int64
			must(conn.QueryRow(ctx, fmt.Sprintf(`SELECT
			    count(*) FILTER (WHERE root_pc = $2 AND quality = $3),
			    count(*) FILTER (WHERE %[1]s @@ %[2]s('simple', $1)),
			    count(*) FILTER (WHERE root_pc = $2 AND quality = $3 AND %[1]s @@ %[2]s('simple', $1))
			  FROM voicing WHERE (root_pc = $2 AND quality = $3) OR %[1]s @@ %[2]s('simple', $1)`, ftsExpr, kind),
				*q.Symbol, *q.RootPc, *q.Quality).Scan(&e, &f, &i))
			p, r := ratio(i, f), ratio(i, e)
			prec.row(*q.Symbol, kind, e, f, i, p, r)
			if f > 0 {
				sumP += p
				nP++
			}
			sumR += r
			tI += i
			tF += f
			tE += e
		}
		summary[kind] = map[string]any{
			"macro_precision_over_symbols_with_hits": sumP / float64(max(nP, 1)),
			"symbols_with_any_fts_hit":               nP,
			"macro_recall":                           sumR / float64(len(chords)),
			"micro_precision":                        ratio(tI, tF),
			"micro_recall":                           ratio(tI, tE),
		}
	}
	must(prec.close())

	// 4. Multilingual glossary (synthetic, deterministic): what FTS configs do with FR/EN terms.
	glossary(ctx, conn, outDir, summary)

	js, _ := json.MarshalIndent(summary, "", "  ")
	must(os.WriteFile(filepath.Join(outDir, "fts_summary.json"), js, 0o644))
	fmt.Println(string(js))
}

func ratio(a, b int64) float64 {
	if b == 0 {
		return 0
	}
	return float64(a) / float64(b)
}

var glossRoots = []struct{ Sym, En, Fr string }{
	{"C", "C", "do"}, {"Db", "D flat", "ré bémol"}, {"D", "D", "ré"}, {"Eb", "E flat", "mi bémol"},
	{"E", "E", "mi"}, {"F", "F", "fa"}, {"F#", "F sharp", "fa dièse"}, {"G", "G", "sol"},
	{"Ab", "A flat", "la bémol"}, {"A", "A", "la"}, {"Bb", "B flat", "si bémol"}, {"B", "B", "si"},
}

var glossQualities = []struct{ Sym, En, Fr string }{
	{"", "major", "majeur"}, {"m", "minor", "mineur"}, {"7", "dominant seventh", "septième de dominante"},
	{"maj7", "major seventh", "septième majeure"}, {"m7", "minor seventh", "mineur septième"},
	{"m7b5", "half-diminished", "demi-diminué"}, {"dim7", "diminished seventh", "septième diminuée"},
	{"sus4", "suspended fourth", "quarte suspendue"}, {"6", "sixth", "sixte"}, {"m6", "minor sixth", "mineur sixte"},
	{"9", "dominant ninth", "neuvième de dominante"}, {"maj9", "major ninth", "neuvième majeure"},
	{"m9", "minor ninth", "mineur neuvième"}, {"add9", "added ninth", "neuvième ajoutée"},
	{"7b9", "seventh flat nine", "septième neuvième bémol"}, {"13", "thirteenth", "treizième"},
	{"aug", "augmented", "augmenté"},
}

// glossaryProbes: query text and the expected glossary symbols (by root/quality predicate).
var glossaryProbes = []struct {
	Text   string
	Expect func(root, qual string) bool
}{
	{"accord de do majeur", func(r, q string) bool { return r == "C" && q == "" }},
	{"do majeur", func(r, q string) bool { return r == "C" && q == "" }},
	{"septième", func(r, q string) bool { return strings.Contains(q, "7") }},
	{"septieme", func(r, q string) bool { return strings.Contains(q, "7") }},
	{"Septième majeure", func(r, q string) bool { return q == "maj7" }},
	{"fa dièse mineur", func(r, q string) bool { return r == "F#" && q == "m" }},
	{"fa diese mineur", func(r, q string) bool { return r == "F#" && q == "m" }},
	{"F sharp minor", func(r, q string) bool { return r == "F#" && q == "m" }},
	{"half diminished", func(r, q string) bool { return q == "m7b5" }},
	{"demi-diminué", func(r, q string) bool { return q == "m7b5" }},
	{"augmented", func(r, q string) bool { return q == "aug" }},
	{"Bossa", func(r, q string) bool { return false }},
	{"drop 2", func(r, q string) bool { return false }},
}

func glossary(ctx context.Context, conn *pgx.Conn, outDir string, summary map[string]any) {
	_, err := conn.Exec(ctx, `CREATE TEMP TABLE term (root text, qual text, symbol text, body text)`)
	must(err)
	for _, r := range glossRoots {
		for _, q := range glossQualities {
			body := fmt.Sprintf("%s%s | %s %s | accord de %s %s", r.Sym, q.Sym, r.En, q.En, r.Fr, q.Fr)
			_, err := conn.Exec(ctx, "INSERT INTO term VALUES ($1,$2,$3,$4)", r.Sym, q.Sym, r.Sym+q.Sym, body)
			must(err)
		}
	}
	out, err := newCSV(filepath.Join(outDir, "fts_glossary.csv"),
		"query", "config", "expected", "matched", "true_positive", "precision", "recall", "tsquery")
	must(err)
	agg := map[string][2]float64{}
	for _, p := range glossaryProbes {
		for _, c := range ftsConfigs {
			vec := strings.ReplaceAll(c.Vec, "$1", "body")
			var tq string
			must(conn.QueryRow(ctx, "SELECT "+c.Query+"::text", p.Text).Scan(&tq))
			rows, err := conn.Query(ctx, "SELECT root, qual FROM term WHERE "+vec+" @@ "+c.Query, p.Text)
			must(err)
			var matched, tp int64
			for rows.Next() {
				var r, q string
				must(rows.Scan(&r, &q))
				matched++
				if p.Expect(r, q) {
					tp++
				}
			}
			must(rows.Err())
			var expected int64
			for _, r := range glossRoots {
				for _, q := range glossQualities {
					if p.Expect(r.Sym, q.Sym) {
						expected++
					}
				}
			}
			pr, rc := ratio(tp, matched), ratio(tp, expected)
			if expected == 0 && matched == 0 {
				pr, rc = 1, 1
			}
			out.row(p.Text, c.Name, expected, matched, tp, pr, rc, tq)
			a := agg[c.Name]
			agg[c.Name] = [2]float64{a[0] + pr, a[1] + rc}
		}
	}
	must(out.close())
	g := map[string]any{}
	for k, v := range agg {
		g[k] = map[string]float64{"macro_precision": v[0] / float64(len(glossaryProbes)), "macro_recall": v[1] / float64(len(glossaryProbes))}
	}
	summary["glossary_synthetic"] = g
}

// HybridTruth is one line of truth_hybrid.jsonl.
type HybridTruth struct {
	ID            string   `json:"id"`
	Instrument    string   `json:"instrument"`
	Symbol        string   `json:"symbol"`
	PoolMatches   int      `json:"pool_matches"`
	FilteredTop10 []string `json:"filtered_top10"`
	FinalTop10    []string `json:"final_top10"`
}

// cmdHybrid compares, for every chord query, SQL filter + exact vector order with the C# hybrid path
// (4096 pool -> ApplyFilters -> playability ranking).
func cmdHybrid(queriesPath, truthDir, outDir string) {
	ctx := context.Background()
	conn, err := connect(ctx)
	must(err)
	defer conn.Close(ctx)
	// Run before any ANN index exists: the planner may then use the btree/GIN filters, and the
	// ORDER BY ..., id over the filtered rows is exact.
	var ann bool
	must(conn.QueryRow(ctx, "SELECT EXISTS (SELECT 1 FROM pg_indexes WHERE indexdef ILIKE '%hnsw%' OR indexdef ILIKE '%ivfflat%')").Scan(&ann))
	if ann {
		must(fmt.Errorf("hybrid must run with no ANN index present"))
	}
	qs, err := readJSONL[Query](queriesPath)
	must(err)
	hts, err := readJSONL[HybridTruth](filepath.Join(truthDir, "truth_hybrid.jsonl"))
	must(err)
	qBy := map[string]Query{}
	for _, q := range qs {
		qBy[q.ID] = q
	}
	out, err := newCSV(filepath.Join(outDir, "hybrid_per_query.csv"),
		"query", "instrument", "variant", "returned", "csharp_pool_matches", "corpus_matches",
		"overlap_filtered_top10", "ordered_equal_filtered_top10", "overlap_final_top10", "rows_matching_csharp_semantics", "latency_ms")
	must(err)
	type agg struct {
		n, ordEq, starved, starvedGain int
		ovF, ovFinal, sem, ret         float64
		ms                             []float64
	}
	aggs := map[string]*agg{}
	for _, ht := range hts {
		q := qBy[ht.ID]
		where := []string{"root_pc = $2", "quality = $3"}
		args := []any{pgvector.NewVector(q.F32()), *q.RootPc, *q.Quality}
		if len(q.ChordTones) > 0 {
			tones := make([]int16, len(q.ChordTones))
			for i, t := range q.ChordTones {
				tones[i] = int16(t)
			}
			args = append(args, tones)
			where = append(where, fmt.Sprintf("pc_set <@ $%d::smallint[]", len(args)))
		}
		if q.Instrument != "" {
			where = append(where, "instrument = '"+q.Instrument+"'")
		}
		var corpus int64
		// $1 (the query vector) is unused by the count; the cast only gives it a type.
		must(conn.QueryRow(ctx, "SELECT count(*) FROM voicing WHERE $1::vector IS NOT NULL AND "+strings.Join(where, " AND "), args...).Scan(&corpus))
		// C#-semantics predicate (same placeholders), used to score the FTS variant's output.
		semPred := strings.Join(where[:len(where)-b2i(q.Instrument != "")], " AND ")

		variants := []struct {
			Name, SQL string
			Args      []any
		}{
			{"key_pushdown", "SELECT id, instrument, diagram, (" + semPred + ") FROM voicing WHERE " + strings.Join(where, " AND ") +
				" ORDER BY embedding <#> $1, id LIMIT 10", args},
		}
		ftsWhere := ftsExpr + " @@ plainto_tsquery('simple', $" + fmt.Sprint(len(args)+1) + ")"
		if q.Instrument != "" {
			ftsWhere += " AND instrument = '" + q.Instrument + "'"
		}
		variants = append(variants, struct {
			Name, SQL string
			Args      []any
		}{
			"fts_filter", "SELECT id, instrument, diagram, coalesce(" + semPred + ", false) FROM voicing WHERE " + ftsWhere +
				" ORDER BY embedding <#> $1, id LIMIT 10", append(append([]any{}, args...), *q.Symbol)})

		for _, v := range variants {
			t0 := clockUs()
			rows, err := conn.Query(ctx, v.SQL, v.Args...)
			must(err)
			var got []string
			sem := 0
			for rows.Next() {
				var id int64
				var instr, diag string
				var ok bool
				must(rows.Scan(&id, &instr, &diag, &ok))
				got = append(got, rowKey(instr, diag))
				if ok {
					sem++
				}
			}
			must(rows.Err())
			ms := (clockUs() - t0) / 1000
			ovF, ordEq := overlap(got, ht.FilteredTop10)
			ovFinal, _ := overlap(got, ht.FinalTop10)
			out.row(ht.ID, ht.Instrument, v.Name, len(got), ht.PoolMatches, corpus, ovF, b2i(ordEq), ovFinal, sem, ms)
			a := aggs[v.Name]
			if a == nil {
				a = &agg{}
				aggs[v.Name] = a
			}
			a.n++
			a.ovF += ovF
			a.ovFinal += ovFinal
			a.ret += float64(len(got))
			a.ms = append(a.ms, ms)
			if len(got) > 0 {
				a.sem += float64(sem) / float64(len(got))
			} else {
				a.sem += 1
			}
			if ordEq {
				a.ordEq++
			}
			if ht.PoolMatches < 10 && int64(ht.PoolMatches) < corpus {
				a.starved++
				if len(got) > len(ht.FilteredTop10) {
					a.starvedGain++
				}
			}
		}
	}
	must(out.close())
	sum := map[string]any{}
	for k, a := range aggs {
		n := float64(a.n)
		sum[k] = map[string]any{
			"queries": a.n, "mean_overlap_with_csharp_filtered_top10": a.ovF / n,
			"ordered_equal_to_csharp_filtered_top10":             float64(a.ordEq) / n,
			"mean_overlap_with_csharp_final_top10":               a.ovFinal / n,
			"mean_fraction_rows_matching_csharp_chord_semantics": a.sem / n,
			"mean_rows_returned":                                 a.ret / n,
			"queries_where_csharp_pool_starved":                  a.starved,
			"starved_queries_where_sql_returned_more":            a.starvedGain,
			"p50_ms": percentile(a.ms, .5), "p95_ms": percentile(a.ms, .95),
		}
	}
	js, _ := json.MarshalIndent(sum, "", "  ")
	must(os.WriteFile(filepath.Join(outDir, "hybrid_summary.json"), js, 0o644))
	fmt.Println(string(js))
}

// overlap returns |got ∩ want| / max(len(want),1) over the first 10, and whether both lists are identical.
func overlap(got, want []string) (float64, bool) {
	ws := map[string]bool{}
	for _, w := range want {
		ws[w] = true
	}
	n := 0
	for _, g := range got {
		if ws[g] {
			n++
		}
	}
	eq := len(got) == len(want)
	for i := 0; eq && i < len(got); i++ {
		eq = got[i] == want[i]
	}
	d := len(want)
	if d == 0 {
		if len(got) == 0 {
			return 1, eq
		}
		return 0, eq
	}
	return float64(n) / float64(d), eq
}
