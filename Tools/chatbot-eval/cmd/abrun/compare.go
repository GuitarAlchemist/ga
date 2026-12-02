package main

import (
	"fmt"
	"io"
	"path/filepath"
	"sort"
	"strings"
	"time"

	"github.com/GuitarAlchemist/ga/Tools/chatbot-eval/internal/evalrun"
)

// setCount is the deterministic result of one case file in one run.
type setCount struct{ Passed, Total int }

// armRun is one run of one arm, read back from its own directory.
type armRun struct {
	Arm    string
	Index  int
	Sets   map[string]setCount
	Run    evalrun.Run
	Judged bool
}

// loadArmRun reads <dir>/<set>.json for every case file and, when judged, <dir>/judge.jsonl.
// It reads only these exact paths, never a pattern, so nothing else in dir can leak in.
func loadArmRun(dir, arm string, index int, sets []string, judged bool) (armRun, error) {
	paths := make([]string, len(sets))
	for i, s := range sets {
		paths[i] = filepath.Join(dir, s+".json")
	}
	run, err := evalrun.Load(paths, "")
	if err != nil {
		return armRun{}, err
	}
	ar := armRun{Arm: arm, Index: index, Sets: map[string]setCount{}, Run: run, Judged: judged}
	for i, s := range sets {
		cases, err := evalrun.ReadConvo(paths[i])
		if err != nil {
			return ar, err
		}
		var c setCount
		for _, k := range cases {
			c.Total++
			if k.DetOK {
				c.Passed++
			}
		}
		ar.Sets[s] = c
	}
	if judged {
		if err := ar.Run.AddJudge(filepath.Join(dir, "judge.jsonl")); err != nil {
			return ar, err
		}
	}
	return ar, nil
}

// caseDiff is a case good in a different share of runs in the two arms.
type caseDiff struct {
	ID                 string
	BaseGood, CandGood int // runs in which the case was good
	BaseRuns, CandRuns int
	Regression         bool   // good in every base run, good in no candidate run
	Note               string // why the worse arm's case was not good, from its first such run
}

type routeCount struct {
	Route string
	Runs  int
}

// routeShift is a case whose answering agents differ between the arms.
type routeShift struct {
	ID         string
	Base, Cand []routeCount
}

type comparison struct {
	Differs     []caseDiff
	Shifts      []routeShift
	Regressions []string
}

// compare finds the cases whose outcome or routing differs between the arms. A case missing
// from a run counts as not good in that run.
func compare(base, cand []armRun) comparison {
	ids := map[string]bool{}
	for _, runs := range [][]armRun{base, cand} {
		for _, r := range runs {
			for id := range r.Run.Cases {
				ids[id] = true
			}
		}
	}
	sorted := make([]string, 0, len(ids))
	for id := range ids {
		sorted = append(sorted, id)
	}
	sort.Strings(sorted)

	var c comparison
	for _, id := range sorted {
		bg, cg := goodRuns(base, id), goodRuns(cand, id)
		if bg*len(cand) != cg*len(base) {
			d := caseDiff{ID: id, BaseGood: bg, CandGood: cg, BaseRuns: len(base), CandRuns: len(cand)}
			d.Regression = bg == len(base) && cg == 0
			if bg*len(cand) > cg*len(base) {
				d.Note = "candidate: " + whyNotGood(cand, id)
			} else {
				d.Note = "base: " + whyNotGood(base, id)
			}
			c.Differs = append(c.Differs, d)
			if d.Regression {
				c.Regressions = append(c.Regressions, id)
			}
		}
		br, cr := routes(base, id), routes(cand, id)
		if len(br) > 0 && len(cr) > 0 && !sameRoutes(br, cr) {
			c.Shifts = append(c.Shifts, routeShift{ID: id, Base: br, Cand: cr})
		}
	}
	return c
}

// decide turns a comparison into the A/B result. An arm run that could not measure (no case,
// fewer cases than its case files declare, a transport failure, a failed status probe recorded by
// convo) makes the A/B INCONCLUSIVE: a dead base arm would otherwise hide every regression. Judge
// errors are not checked here: judge exits 2 on any, which already stops the arm.
func decide(base, cand []armRun, c comparison) evalrun.Result {
	var res evalrun.Result
	for _, runs := range [][]armRun{base, cand} {
		for _, r := range runs {
			for _, p := range r.Run.Problems(-1) {
				res.Add(evalrun.Inconclusive, fmt.Sprintf("%s run %d: %s", r.Arm, r.Index, p))
			}
		}
	}
	if len(c.Regressions) > 0 {
		res.Add(evalrun.Fail, fmt.Sprintf("%d consistent regression(s)", len(c.Regressions)))
	}
	return res
}

func goodRuns(runs []armRun, id string) int {
	n := 0
	for _, r := range runs {
		if o, ok := r.Run.Cases[id]; ok && o.Good() {
			n++
		}
	}
	return n
}

func whyNotGood(runs []armRun, id string) string {
	for _, r := range runs {
		o, ok := r.Run.Cases[id]
		switch {
		case !ok:
			return fmt.Sprintf("missing from run %d", r.Index)
		case o.Judge == "fail":
			return "judge fail: " + trim(o.Reason, 200)
		case !o.DetOK:
			return "checks failed: " + trim(strings.Join(o.Fails, "; "), 200)
		}
	}
	return ""
}

// routes counts, per distinct sequence of answering agents, the runs that took it.
func routes(runs []armRun, id string) []routeCount {
	counts := map[string]int{}
	for _, r := range runs {
		o, ok := r.Run.Cases[id]
		if !ok {
			continue
		}
		agents := make([]string, len(o.Agents))
		for i, a := range o.Agents {
			if a == "" {
				a = "(none)"
			}
			agents[i] = a
		}
		counts[strings.Join(agents, " > ")]++
	}
	out := make([]routeCount, 0, len(counts))
	for route, n := range counts {
		out = append(out, routeCount{route, n})
	}
	sort.Slice(out, func(i, j int) bool {
		if out[i].Runs != out[j].Runs {
			return out[i].Runs > out[j].Runs
		}
		return out[i].Route < out[j].Route
	})
	return out
}

// sameRoutes reports whether both arms took the same set of routes, whatever their counts.
func sameRoutes(a, b []routeCount) bool {
	if len(a) != len(b) {
		return false
	}
	in := map[string]bool{}
	for _, r := range a {
		in[r.Route] = true
	}
	for _, r := range b {
		if !in[r.Route] {
			return false
		}
	}
	return true
}

type header struct {
	BaseURL, CandURL string
	CaseFiles        []string
	Out              string
	Judged           bool
}

func writeSummary(w io.Writer, h header, sets []string, base, cand []armRun, c comparison) {
	status := "no consistent regression"
	if n := len(c.Regressions); n > 0 {
		status = fmt.Sprintf("**%d consistent regression(s)**", n)
	}
	judge := "judged"
	if !h.Judged {
		judge = "not judged"
	}
	if res := decide(base, cand, c); res.Status == evalrun.Inconclusive {
		fmt.Fprintf(w, "## Chatbot A/B: INCONCLUSIVE\n\nAn arm could not be measured, so this is not a pass (%s counted anyway):\n\n", strings.Trim(status, "*"))
		for _, r := range res.Reasons {
			fmt.Fprintf(w, "- %s\n", r)
		}
		fmt.Fprintln(w)
	} else {
		fmt.Fprintf(w, "## Chatbot A/B: %s\n\n", status)
	}
	fmt.Fprintf(w, "- base: %s%s\n- candidate: %s%s\n- cases: %s; %d run(s) per arm, %s\n- outputs: `%s`\n- generated %s by abrun %s\n\n",
		h.BaseURL, hostInfo(base), h.CandURL, hostInfo(cand), strings.Join(h.CaseFiles, ", "), max(len(base), len(cand)), judge, h.Out,
		time.Now().UTC().Format(time.RFC3339), evalrun.ToolRevision())

	fmt.Fprint(w, "| arm | run |")
	for _, s := range sets {
		fmt.Fprintf(w, " %s |", s)
	}
	fmt.Fprintln(w, " judge pass/fail/error | diagrams checked/unverified | judge cost |")
	fmt.Fprint(w, "|---|---|")
	fmt.Fprint(w, strings.Repeat("---|", len(sets)))
	fmt.Fprintln(w, "---|---|---|")
	for _, r := range append(append([]armRun{}, base...), cand...) {
		fmt.Fprintf(w, "| %s | %d |", r.Arm, r.Index)
		for _, s := range sets {
			sc := r.Sets[s]
			fmt.Fprintf(w, " %d/%d |", sc.Passed, sc.Total)
		}
		var pass, fail, checked, unverified int
		for _, o := range r.Run.Cases {
			switch o.Judge {
			case "pass":
				pass++
			case "fail":
				fail++
			}
			checked += o.VoicingsChecked
			unverified += o.VoicingsUnverified
		}
		if r.Judged {
			fmt.Fprintf(w, " %d/%d/%d | %d/%d | $%.4f |\n", pass, fail, r.Run.JudgeErrors, checked, unverified, r.Run.Cost)
		} else {
			fmt.Fprintf(w, " - | %d/%d | - |\n", checked, unverified)
		}
	}
	fmt.Fprintln(w)

	fmt.Fprintf(w, "### Outcome differs between arms (%d)\n\n", len(c.Differs))
	if len(c.Differs) == 0 {
		fmt.Fprint(w, "None.\n\n")
	} else {
		fmt.Fprint(w, "Runs in which the case was good (checks passed, judge did not fail). A consistent regression fails in every candidate run and passes in every base run.\n\n")
		for _, d := range c.Differs {
			fmt.Fprintf(w, "- `%s`: base %d/%d, candidate %d/%d", d.ID, d.BaseGood, d.BaseRuns, d.CandGood, d.CandRuns)
			if d.Regression {
				fmt.Fprint(w, " **consistent regression**")
			}
			if d.Note != "" {
				fmt.Fprintf(w, "; %s", d.Note)
			}
			fmt.Fprintln(w)
		}
		fmt.Fprintln(w)
	}

	fmt.Fprintf(w, "### Routing shifts (%d)\n\n", len(c.Shifts))
	if len(c.Shifts) == 0 {
		fmt.Fprint(w, "None.\n\n")
		return
	}
	fmt.Fprint(w, "Answering agent of each turn, with the number of runs that took that route.\n\n")
	for _, s := range c.Shifts {
		fmt.Fprintf(w, "- `%s`: base %s; candidate %s\n", s.ID, formatRoutes(s.Base), formatRoutes(s.Cand))
	}
	fmt.Fprintln(w)
}

// hostInfo is what the first run of an arm recorded about its host and case files.
func hostInfo(runs []armRun) string {
	if len(runs) == 0 || len(runs[0].Run.Provenance) == 0 || runs[0].Run.Provenance[0] == nil {
		return ""
	}
	var b strings.Builder
	for i, p := range runs[0].Run.Provenance {
		if p == nil {
			continue
		}
		if i == 0 {
			fmt.Fprintf(&b, " (status %s", strings.TrimSpace(string(p.HostStatus)))
			if len(p.HostVersion) > 0 {
				fmt.Fprintf(&b, "; version %s", strings.TrimSpace(string(p.HostVersion)))
			}
			fmt.Fprintf(&b, "; convo %s", p.ToolRevision)
		}
		fmt.Fprintf(&b, "; `%s` sha256 %s", p.CaseFile, p.CaseFileSHA256)
	}
	b.WriteString(")")
	return b.String()
}

func formatRoutes(rs []routeCount) string {
	parts := make([]string, len(rs))
	for i, r := range rs {
		parts[i] = fmt.Sprintf("`%s` (%d)", r.Route, r.Runs)
	}
	return strings.Join(parts, ", ")
}

func trim(s string, n int) string {
	s = strings.ReplaceAll(s, "\n", " ")
	if len(s) > n {
		return s[:n] + "…"
	}
	return s
}
