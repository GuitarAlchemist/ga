"""Deterministic fixture test (real DuckDB). Run: python test_fixture.py"""
import pathlib, subprocess, sys, tempfile, unittest
here = pathlib.Path(__file__).parent
class T(unittest.TestCase):
    def test_fixture(self):
        with tempfile.TemporaryDirectory() as t:
            subprocess.check_call([sys.executable, str(here/"extract_project_graph.py"), "--dir", str(here/"fixture"), t])
            out = subprocess.check_output([sys.executable, str(here/"run.py"), str(here/"fixture/mutation.json"), t, "fix1"], text=True)
        q1, q2 = out.split("-- duckdb")[1:3]
        rows = lambda s: [l for l in s.splitlines() if l.startswith("| ") and "---" not in l][1:]
        # Q1: ranked by survived+uncovered desc: C/x=5, Z/orphan=4, A/y=0
        self.assertEqual([r.split("|")[1].strip() for r in rows(q1)], ["C/x.cs", "Z/orphan.cs", "A/y.cs"])
        self.assertIn("| C/x.cs | 5 | 3 | 2 | 1 | 5 |", rows(q1)[0])
        # Q2: C has fan_in 2 (A,B), fan_out 0; orphan has no project -> flagged, NULL degree
        r = {l.split("|")[1].strip(): l for l in rows(q2)}
        self.assertIn("| C/C.csproj | 3 | 2 | 5 | 1 | 2 | 0 |", r["C/x.cs"])
        self.assertIn("project-not-found", r["Z/orphan.cs"])
        self.assertIn("| A/A.csproj | 0 | 0 | 9 | 0 | 0 | 1 |", r["A/y.cs"])
if __name__ == "__main__": unittest.main()
