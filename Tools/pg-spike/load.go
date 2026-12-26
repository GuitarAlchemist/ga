package main

import (
	"context"
	"encoding/csv"
	"fmt"
	"io"
	"os"
	"sort"
	"strconv"
	"time"

	"github.com/jackc/pgx/v5"
	"github.com/pgvector/pgvector-go"
)

// csRow is one line of rows_cs.csv (C# OptickSearchStrategy.ParseChordName + vector checksums).
type csRow struct {
	Instrument string
	RootPc     *int16
	Quality    *string
	BassPc     *int16
	Sum, SumSq float64
}

func readCSRows(path string) ([]csRow, error) {
	f, err := os.Open(path)
	if err != nil {
		return nil, err
	}
	defer f.Close()
	r := csv.NewReader(f)
	if _, err := r.Read(); err != nil {
		return nil, err
	}
	var out []csRow
	for {
		rec, err := r.Read()
		if err == io.EOF {
			break
		}
		if err != nil {
			return nil, err
		}
		row := csRow{Instrument: rec[1]}
		if rec[2] != "" {
			v, _ := strconv.Atoi(rec[2])
			x := int16(v)
			row.RootPc = &x
			q := rec[3]
			row.Quality = &q
		}
		if rec[4] != "" {
			v, _ := strconv.Atoi(rec[4])
			x := int16(v)
			row.BassPc = &x
		}
		row.Sum, _ = strconv.ParseFloat(rec[5], 64)
		row.SumSq, _ = strconv.ParseFloat(rec[6], 64)
		out = append(out, row)
	}
	return out, nil
}

// cmdVerify: the Go OPTK reader must agree with the C# reader on every row.
func cmdVerify(index, rowsCsv string) {
	o, err := OpenOptk(index)
	must(err)
	cs, err := readCSRows(rowsCsv)
	must(err)
	fmt.Printf("header: dim=%d count=%d schema_hash=%08X layout=%q\n", o.Dim, o.Count, o.SchemaHash, compactLayoutV4())
	for k, r := range o.Ranges {
		fmt.Printf("  %s: first=%d count=%d\n", InstrumentNames[k], r[0], r[1])
	}
	if int64(len(cs)) != o.Count {
		must(fmt.Errorf("C# rows=%d go count=%d", len(cs), o.Count))
	}
	mism, instrMism := 0, 0
	keys := map[string]int{}
	for i := int64(0); i < o.Count; i++ {
		v := o.Vec(i)
		var s, s2 float64
		for _, x := range v {
			s += float64(x)
			s2 += float64(x) * float64(x)
		}
		if s != cs[i].Sum || s2 != cs[i].SumSq {
			mism++
		}
		m, err := o.Meta(i)
		must(err)
		if m.Instrument != cs[i].Instrument || o.InstrumentOf(i) != m.Instrument {
			instrMism++
		}
		keys[rowKey(m.Instrument, m.Diagram)]++
	}
	dups := 0
	for _, n := range keys {
		if n > 1 {
			dups += n - 1
		}
	}
	fmt.Printf("vector checksum mismatches vs C#: %d / %d\n", mism, o.Count)
	fmt.Printf("instrument mismatches (meta vs C# vs range): %d\n", instrMism)
	fmt.Printf("distinct instrument|diagram keys: %d (duplicate rows: %d)\n", len(keys), dups)
}

const schemaSQL = `
DROP TABLE IF EXISTS voicing CASCADE;
CREATE TABLE voicing (
    id               bigint      NOT NULL,  -- OPTK row index
    instrument       text        NOT NULL,
    diagram          text        NOT NULL,
    midi_notes       smallint[]  NOT NULL,
    pc_set           smallint[]  NOT NULL,  -- distinct pitch classes, ascending
    min_midi         smallint,
    max_midi         smallint,
    quality_inferred text,
    root_pc          smallint,              -- OptickSearchStrategy.ParseChordName(quality_inferred)
    quality          text,
    bass_pc          smallint,
    embedding        vector(124) NOT NULL,  -- OPTK compact vector, bit-identical
    PRIMARY KEY (instrument, id)
) PARTITION BY LIST (instrument);
CREATE TABLE voicing_guitar  PARTITION OF voicing FOR VALUES IN ('guitar');
CREATE TABLE voicing_bass    PARTITION OF voicing FOR VALUES IN ('bass');
CREATE TABLE voicing_ukulele PARTITION OF voicing FOR VALUES IN ('ukulele');
`

func cmdLoad(index, rowsCsv, outCsv string) {
	ctx := context.Background()
	o, err := OpenOptk(index)
	must(err)
	cs, err := readCSRows(rowsCsv)
	must(err)
	conn, err := connect(ctx)
	must(err)
	defer conn.Close(ctx)
	_, err = conn.Exec(ctx, schemaSQL)
	must(err)

	t0 := time.Now()
	i := int64(0)
	src := pgx.CopyFromFunc(func() ([]any, error) {
		if i >= o.Count {
			return nil, nil
		}
		m, err := o.Meta(i)
		if err != nil {
			return nil, err
		}
		midi := make([]int16, len(m.MidiNotes))
		pcs := map[int16]bool{}
		var lo, hi *int16
		for k, n := range m.MidiNotes {
			midi[k] = int16(n)
			pcs[int16(((n%12)+12)%12)] = true
			if lo == nil || int16(n) < *lo {
				x := int16(n)
				lo = &x
			}
			if hi == nil || int16(n) > *hi {
				x := int16(n)
				hi = &x
			}
		}
		pcSet := make([]int16, 0, len(pcs))
		for p := range pcs {
			pcSet = append(pcSet, p)
		}
		sort.Slice(pcSet, func(a, b int) bool { return pcSet[a] < pcSet[b] })
		var q *string
		if m.HasQuality {
			q = &m.Quality
		}
		row := []any{i, m.Instrument, m.Diagram, midi, pcSet, lo, hi, q,
			cs[i].RootPc, cs[i].Quality, cs[i].BassPc, pgvector.NewVector(o.Vec(i))}
		i++
		return row, nil
	})
	n, err := conn.CopyFrom(ctx, pgx.Identifier{"voicing"},
		[]string{"id", "instrument", "diagram", "midi_notes", "pc_set", "min_midi", "max_midi",
			"quality_inferred", "root_pc", "quality", "bass_pc", "embedding"}, src)
	must(err)
	copySec := time.Since(t0).Seconds()
	t1 := time.Now()
	_, err = conn.Exec(ctx, "ANALYZE voicing")
	must(err)
	analyzeSec := time.Since(t1).Seconds()
	fmt.Printf("copied %d rows in %.1fs, analyze %.1fs\n", n, copySec, analyzeSec)

	out, err := newCSV(outCsv, "step", "seconds", "rows")
	must(err)
	out.row("copy", copySec, n)
	out.row("analyze", analyzeSec, n)
	must(out.close())
}

// cmdVerifyLoaded reads a deterministic sample of vectors back from PostgreSQL and
// compares them bit-for-bit with the OPTK file.
func cmdVerifyLoaded(index string, sample int) {
	ctx := context.Background()
	o, err := OpenOptk(index)
	must(err)
	conn, err := connect(ctx)
	must(err)
	defer conn.Close(ctx)
	bad := 0
	step := o.Count / int64(sample)
	for k := int64(0); k < int64(sample); k++ {
		id := k * step
		var v pgvector.Vector
		must(conn.QueryRow(ctx, "SELECT embedding FROM voicing WHERE id=$1", id).Scan(&v))
		f := o.Vec(id)
		for j, x := range v.Slice() {
			if x != f[j] {
				bad++
				break
			}
		}
	}
	var total int64
	must(conn.QueryRow(ctx, "SELECT count(*) FROM voicing").Scan(&total))
	fmt.Printf("rows in PostgreSQL: %d; sampled %d vectors, %d differ bitwise from the file\n", total, sample, bad)
}
