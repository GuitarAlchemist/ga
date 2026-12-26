package main

import (
	"bufio"
	"context"
	"encoding/csv"
	"encoding/json"
	"fmt"
	"math"
	"os"
	"sort"
	"strconv"
	"strings"

	"github.com/jackc/pgx/v5"
	"github.com/jackc/pgx/v5/pgxpool"
	pgxvec "github.com/pgvector/pgvector-go/pgx"
)

func dsn() string {
	if v := os.Getenv("PGSPIKE_DSN"); v != "" {
		return v
	}
	return "postgres://spike:spike@127.0.0.1:55432/optick?sslmode=disable"
}

func connect(ctx context.Context) (*pgx.Conn, error) {
	c, err := pgx.Connect(ctx, dsn())
	if err != nil {
		return nil, err
	}
	return c, pgxvec.RegisterTypes(ctx, c)
}

func pool(ctx context.Context, size int32) (*pgxpool.Pool, error) {
	cfg, err := pgxpool.ParseConfig(dsn())
	if err != nil {
		return nil, err
	}
	cfg.MaxConns = size
	cfg.MinConns = size
	cfg.AfterConnect = func(ctx context.Context, c *pgx.Conn) error { return pgxvec.RegisterTypes(ctx, c) }
	return pgxpool.NewWithConfig(ctx, cfg)
}

// Query is one line of queries.jsonl (shared with the C# harness).
type Query struct {
	ID         string    `json:"id"`
	Kind       string    `json:"kind"`
	Instrument string    `json:"instrument"`
	Symbol     *string   `json:"symbol,omitempty"`
	RootPc     *int      `json:"root_pc,omitempty"`
	Quality    *string   `json:"quality,omitempty"`
	BassPc     *int      `json:"bass_pc,omitempty"`
	ChordTones []int     `json:"chord_tones,omitempty"`
	Vec        []float64 `json:"vec"`
}

func (q Query) F32() []float32 {
	v := make([]float32, len(q.Vec))
	for i, x := range q.Vec {
		v[i] = float32(x) // same narrowing as OptickSearchStrategy.SearchInternal
	}
	return v
}

func readJSONL[T any](path string) ([]T, error) {
	f, err := os.Open(path)
	if err != nil {
		return nil, err
	}
	defer f.Close()
	var out []T
	sc := bufio.NewScanner(f)
	sc.Buffer(make([]byte, 64<<20), 64<<20)
	for sc.Scan() {
		if len(sc.Bytes()) == 0 {
			continue
		}
		var t T
		if err := json.Unmarshal(sc.Bytes(), &t); err != nil {
			return nil, err
		}
		out = append(out, t)
	}
	return out, sc.Err()
}

func writeJSONL[T any](path string, rows []T) error {
	f, err := os.Create(path)
	if err != nil {
		return err
	}
	defer f.Close()
	w := bufio.NewWriter(f)
	enc := json.NewEncoder(w)
	for _, r := range rows {
		if err := enc.Encode(r); err != nil {
			return err
		}
	}
	return w.Flush()
}

type csvOut struct {
	f *os.File
	w *csv.Writer
}

func newCSV(path string, header ...string) (*csvOut, error) {
	f, err := os.Create(path)
	if err != nil {
		return nil, err
	}
	w := csv.NewWriter(f)
	return &csvOut{f, w}, w.Write(header)
}

// newCSVAppend appends to an existing CSV, writing the header only for a new file.
func newCSVAppend(path string, header ...string) (*csvOut, error) {
	_, statErr := os.Stat(path)
	f, err := os.OpenFile(path, os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o644)
	if err != nil {
		return nil, err
	}
	w := csv.NewWriter(f)
	if os.IsNotExist(statErr) {
		err = w.Write(header)
	}
	return &csvOut{f, w}, err
}

func (c *csvOut) row(vals ...any) {
	s := make([]string, len(vals))
	for i, v := range vals {
		switch x := v.(type) {
		case float64:
			s[i] = strconv.FormatFloat(x, 'g', -1, 64)
		case float32:
			s[i] = strconv.FormatFloat(float64(x), 'g', -1, 32)
		default:
			s[i] = fmt.Sprint(x)
		}
	}
	_ = c.w.Write(s)
}

func (c *csvOut) close() error { c.w.Flush(); return c.f.Close() }

func percentile(xs []float64, p float64) float64 {
	if len(xs) == 0 {
		return math.NaN()
	}
	s := append([]float64(nil), xs...)
	sort.Float64s(s)
	i := int(math.Ceil(p*float64(len(s)))) - 1
	if i < 0 {
		i = 0
	}
	return s[i]
}

// rowKey is the identity the C# harness emits: instrument|diagram.
func rowKey(instrument, diagram string) string { return instrument + "|" + diagram }

func must(err error) {
	if err != nil {
		fmt.Fprintln(os.Stderr, "error:", err)
		os.Exit(1)
	}
}

func instrumentWhere(instr string) string {
	if instr == "" {
		return ""
	}
	return " WHERE instrument = '" + strings.ReplaceAll(instr, "'", "") + "'"
}
