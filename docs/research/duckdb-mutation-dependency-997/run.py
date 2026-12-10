"""Run Q1/Q2 with real DuckDB. Usage: run.py <mutation.json> <graph_dir> <graph_ref> [outdir]"""
import sys, pathlib, duckdb
here = pathlib.Path(__file__).parent
mj, gd, gref = sys.argv[1:4]
out = pathlib.Path(sys.argv[4]) if len(sys.argv) > 4 else None
con = duckdb.connect()
for k, v in (("mutation_json", mj), ("graph_dir", gd), ("graph_ref", gref)):
    con.execute(f"SET VARIABLE {k} = '{v}'")
def collect(sql_file):
    last = None
    for stmt in (here / sql_file).read_text().split(";\n"):
        body = "\n".join(l for l in stmt.splitlines() if not l.strip().startswith("--")).strip().rstrip(";")
        if not body: continue
        r = con.execute(body)
        if body.upper().startswith(("SELECT", "WITH")): last = (r.description, r.fetchall())
    return last
results = {}
for f in ("q1_mutation_rank.sql", "q2_join_dependency.sql"):
    desc, rows = collect(f)
    cols = [d[0] for d in desc]
    results[f] = (cols, rows)
    md = "| " + " | ".join(cols) + " |\n|" + "---|" * len(cols) + "\n" + "\n".join("| " + " | ".join(str(c) for c in r) + " |" for r in rows)
    print(f"-- duckdb {duckdb.__version__} -- {f}\n{md}\n")
    if out: (out / f.replace(".sql", ".md")).write_text(f"duckdb {duckdb.__version__}\n\n{md}\n")
