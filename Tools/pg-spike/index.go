package main

import (
	"context"
	"fmt"
	"time"
)

// FTS expression shared by the GIN index and every FTS query (must match exactly).
const ftsExpr = "to_tsvector('simple'::regconfig, coalesce(quality_inferred, ''))"

var indexSQL = map[string][]string{
	"btree": {"CREATE INDEX voicing_root_quality ON voicing (root_pc, quality)"},
	"fts":   {"CREATE INDEX voicing_fts ON voicing USING gin ((" + ftsExpr + "))"},
	// One HNSW per partition (created through the parent). pgvector defaults m=16, ef_construction=64.
	"hnsw": {
		"SET maintenance_work_mem = '1GB'",
		"SET max_parallel_maintenance_workers = 3",
		"CREATE INDEX voicing_hnsw ON voicing USING hnsw (embedding vector_ip_ops) WITH (m = 16, ef_construction = 64)",
	},
	// pgvector guidance: lists = rows / 1000 below 1M rows (guitar 397,933; bass 8,468; ukulele 8,163).
	"ivfflat": {
		"SET maintenance_work_mem = '1GB'",
		"SET max_parallel_maintenance_workers = 3",
		"CREATE INDEX voicing_guitar_ivf ON voicing_guitar USING ivfflat (embedding vector_ip_ops) WITH (lists = 398)",
		"CREATE INDEX voicing_bass_ivf ON voicing_bass USING ivfflat (embedding vector_ip_ops) WITH (lists = 8)",
		"CREATE INDEX voicing_ukulele_ivf ON voicing_ukulele USING ivfflat (embedding vector_ip_ops) WITH (lists = 8)",
	},
	"drop-hnsw":    {"DROP INDEX IF EXISTS voicing_hnsw"},
	"drop-ivfflat": {"DROP INDEX IF EXISTS voicing_guitar_ivf", "DROP INDEX IF EXISTS voicing_bass_ivf", "DROP INDEX IF EXISTS voicing_ukulele_ivf"},
}

func cmdIndex(what, outCsv string) {
	ctx := context.Background()
	conn, err := connect(ctx)
	must(err)
	defer conn.Close(ctx)
	stmts, ok := indexSQL[what]
	if !ok {
		must(fmt.Errorf("unknown index %q", what))
	}
	t0 := time.Now()
	for _, s := range stmts {
		_, err := conn.Exec(ctx, s)
		must(err)
	}
	sec := time.Since(t0).Seconds()
	out, err := newCSVAppend(outCsv, "step", "seconds")
	must(err)
	out.row("index_"+what, sec)
	must(out.close())
	fmt.Printf("index %s: %.1fs\n", what, sec)
}

// cmdSizes records every voicing relation's heap/index/TOAST size and the server memory settings.
func cmdSizes(outCsv, label string) {
	ctx := context.Background()
	conn, err := connect(ctx)
	must(err)
	defer conn.Close(ctx)
	out, err := newCSVAppend(outCsv, "label", "relation", "kind", "bytes")
	must(err)
	rows, err := conn.Query(ctx, `
SELECT c.relname, c.relkind::text,
       pg_relation_size(c.oid) + coalesce(pg_total_relation_size(nullif(c.reltoastrelid, 0)), 0)
FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE n.nspname = 'public' AND c.relname LIKE 'voicing%' ORDER BY 1`)
	must(err)
	for rows.Next() {
		var name, kind string
		var bytes int64
		must(rows.Scan(&name, &kind, &bytes))
		out.row(label, name, kind, bytes)
	}
	must(rows.Err())
	var total, db int64
	must(conn.QueryRow(ctx, "SELECT pg_total_relation_size('voicing_guitar') + pg_total_relation_size('voicing_bass') + pg_total_relation_size('voicing_ukulele'), pg_database_size(current_database())").Scan(&total, &db))
	out.row(label, "ALL voicing partitions (heap+toast+indexes)", "total", total)
	out.row(label, "database", "total", db)
	for _, s := range []string{"shared_buffers", "effective_cache_size", "work_mem", "maintenance_work_mem", "max_parallel_workers_per_gather"} {
		var v string
		must(conn.QueryRow(ctx, "SELECT current_setting($1)", s).Scan(&v))
		out.row(label, s, "setting", v)
	}
	must(out.close())
	fmt.Printf("%s: voicing total %.1f MB, database %.1f MB\n", label, float64(total)/1048576, float64(db)/1048576)
}
