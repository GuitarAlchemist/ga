"""Static XML-parsed project graph at a pinned git ref -> edges.csv, projects.csv.

Usage: extract_project_graph.py <git-ref> <outdir>
Uses `git ls-tree`/`git show` so the graph is read at the pinned SHA, not the worktree.
Fixture mode: extract_project_graph.py --dir <dir> <outdir> (reads files from disk).
"""
import csv, subprocess, sys, posixpath
import xml.etree.ElementTree as ET

def load_git(ref):
    names = subprocess.check_output(["git", "ls-tree", "-r", "--name-only", ref], text=True).splitlines()
    projs = [n for n in names if n.endswith((".csproj", ".fsproj"))]
    return {p: subprocess.check_output(["git", "show", f"{ref}:{p}"], text=True, encoding="utf-8-sig") for p in projs}

def load_dir(d):
    import pathlib
    root = pathlib.Path(d)
    return {p.relative_to(root).as_posix(): p.read_text(encoding="utf-8-sig")
            for p in root.rglob("*") if p.suffix in (".csproj", ".fsproj")}

def edges(contents):
    out, missing = [], []
    for proj, xml in sorted(contents.items()):
        for el in ET.fromstring(xml).iter("ProjectReference"):
            inc = el.get("Include")
            if not inc: continue
            tgt = posixpath.normpath(posixpath.join(posixpath.dirname(proj), inc.replace("\\", "/")))
            (out if tgt in contents else missing).append((proj, tgt))
    return out, missing

if __name__ == "__main__":
    if sys.argv[1] == "--dir":
        contents, outdir = load_dir(sys.argv[2]), sys.argv[3]
    else:
        contents, outdir = load_git(sys.argv[1]), sys.argv[2]
    e, m = edges(contents)
    with open(f"{outdir}/projects.csv", "w", newline="") as f:
        w = csv.writer(f); w.writerow(["project"]); [w.writerow([p]) for p in sorted(contents)]
    with open(f"{outdir}/edges.csv", "w", newline="") as f:
        w = csv.writer(f); w.writerow(["from_project", "to_project"]); w.writerows(e)
    print(f"projects={len(contents)} edges={len(e)} unresolved_refs={len(m)}", file=sys.stderr)
