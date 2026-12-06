// evalgate compares a chatbot evaluation run with a baseline run and fails on regressions.
//
// A case is good when the deterministic checks of convo passed and the LLM judge did not fail
// it. A regression is a case that was good in the baseline and is not good now; an improvement
// is the reverse. The summary is Markdown, written for a pull-request comment.
//
//	evalgate -base-convo b1.json,b2.json -base-judge base.jsonl \
//	         -convo c1.json,c2.json -judge cur.jsonl [-tolerance 0] [-max-judge-errors 0] \
//	         [-cases a.yaml,b.yaml] [-summary out.md]
//
// The gate refuses to call a run a pass when it could not measure. Either run (this one or the
// baseline) is INCONCLUSIVE when it cannot be read, holds no case, holds fewer cases than its
// case files declare, has a case with a transport failure (no answer: refused, timeout, non-200,
// cut stream), or has more judge errors than -max-judge-errors (default 0: any case the judge was
// asked about and gave no valid verdict for). The baseline is also INCONCLUSIVE when it holds
// fewer cases than this run although both ran the same case files (or the baseline predates
// provenance, so that cannot be told). With -cases, a case of those files missing from this run is
// INCONCLUSIVE too.
//
// Exit codes: 0 PASS (no regression beyond -tolerance), 1 FAIL (regressions beyond -tolerance),
// 2 INCONCLUSIVE (bad input or a run that could not measure; never a pass).
package main

import (
	"flag"
	"fmt"
	"io"
	"os"
	"sort"
	"strings"
	"time"

	"github.com/GuitarAlchemist/ga/Tools/chatbot-eval/internal/evalrun"
)

// outcome is one case of one run; run is every case of one run.
type (
	outcome = evalrun.Outcome
	run     = evalrun.Run
)

func main() {
	os.Exit(gate(os.Args[1:], os.Stdout, os.Stderr))
}

// options of one gate run.
type options struct {
	Tolerance      int
	MaxJudgeErrors int
	CaseIDs        []string // ids the case files declare (-cases); nil when not given
}

func gate(args []string, stdout, stderr io.Writer) int {
	fs := flag.NewFlagSet("evalgate", flag.ContinueOnError)
	fs.SetOutput(stderr)
	baseConvo := fs.String("base-convo", "", "comma-separated convo JSON files of the baseline")
	baseJudge := fs.String("base-judge", "", "judge JSONL of the baseline")
	curConvo := fs.String("convo", "", "comma-separated convo JSON files of this run")
	curJudge := fs.String("judge", "", "judge JSONL of this run")
	tolerance := fs.Int("tolerance", 0, "regressions allowed before failing")
	maxJudgeErrors := fs.Int("max-judge-errors", 0, "judge errors allowed per run before the gate is INCONCLUSIVE")
	caseFiles := fs.String("cases", "", "comma-separated case files (YAML); a case of theirs missing from this run is INCONCLUSIVE")
	summaryPath := fs.String("summary", "", "write the Markdown summary here (default stdout)")
	fs.Usage = func() {
		fmt.Fprintln(fs.Output(), "usage: evalgate -base-convo ... -convo ... [-base-judge ...] [-judge ...] [flags]")
		fmt.Fprintln(fs.Output(), "exit codes: 0 PASS, 1 FAIL (regressions beyond -tolerance), 2 INCONCLUSIVE (could not measure)")
		fs.PrintDefaults()
	}
	inconclusive := func(a ...any) int {
		fmt.Fprintln(stderr, append([]any{"INCONCLUSIVE:"}, a...)...)
		return int(evalrun.Inconclusive)
	}
	if err := fs.Parse(args); err != nil {
		return int(evalrun.Inconclusive)
	}
	if *baseConvo == "" || *curConvo == "" {
		fs.Usage()
		return inconclusive("-base-convo and -convo are required")
	}
	base, err := evalrun.Load(strings.Split(*baseConvo, ","), *baseJudge)
	if err != nil {
		return inconclusive("baseline:", err)
	}
	cur, err := evalrun.Load(strings.Split(*curConvo, ","), *curJudge)
	if err != nil {
		return inconclusive("this run:", err)
	}
	o := options{Tolerance: *tolerance, MaxJudgeErrors: *maxJudgeErrors}
	if *caseFiles != "" {
		if o.CaseIDs, err = evalrun.CaseIDs(strings.Split(*caseFiles, ",")); err != nil {
			return inconclusive("case files:", err)
		}
	}

	out := stdout
	if *summaryPath != "" {
		f, err := os.Create(*summaryPath)
		if err != nil {
			return inconclusive(err)
		}
		defer f.Close()
		out = f
	}

	res := report(out, base, cur, o)
	fmt.Fprintln(stderr, "RESULT", res.String())
	return res.ExitCode()
}

// trust adds to res why the baseline or this run cannot be trusted as a measurement.
func trust(res *evalrun.Result, base, cur run, o options) {
	for _, p := range cur.Problems(o.MaxJudgeErrors) {
		res.Add(evalrun.Inconclusive, "this run: "+p)
	}
	for _, p := range base.Problems(o.MaxJudgeErrors) {
		res.Add(evalrun.Inconclusive, "baseline: "+p)
	}
	// A thin baseline cannot show regressions on the cases it lacks. New cases are expected only
	// when the case files changed, which needs provenance on both sides to tell.
	if n, m := len(base.Cases), len(cur.Cases); n > 0 && n < m && !caseFilesChanged(base, cur) {
		res.Add(evalrun.Inconclusive, fmt.Sprintf("baseline: it holds %d case(s), fewer than this run's %d, with the same or unrecorded case files", n, m))
	}
	var lacking []string
	for _, id := range o.CaseIDs {
		if _, ok := cur.Cases[id]; !ok {
			lacking = append(lacking, id)
		}
	}
	if len(lacking) > 0 {
		res.Add(evalrun.Inconclusive, fmt.Sprintf("this run lacks %d case(s) of the case files: %s", len(lacking), strings.Join(lacking, ", ")))
	}
}

// caseFilesChanged reports whether both runs record their case files and the files differ.
func caseFilesChanged(base, cur run) bool {
	shas := func(r run) (string, bool) {
		var s []string
		for _, p := range r.Provenance {
			if p == nil {
				return "", false
			}
			s = append(s, p.CaseFileSHA256)
		}
		sort.Strings(s)
		return strings.Join(s, ","), len(s) > 0
	}
	b, okB := shas(base)
	c, okC := shas(cur)
	return okB && okC && b != c
}

// report writes the summary and returns the gate's result.
func report(w io.Writer, base, cur run, o options) evalrun.Result {
	ids := make([]string, 0, len(cur.Cases))
	for id := range cur.Cases {
		ids = append(ids, id)
	}
	sort.Strings(ids)

	var regressions, improvements, stillBad []string
	for _, id := range ids {
		now := cur.Cases[id]
		before, known := base.Cases[id]
		switch {
		case known && before.Good() && !now.Good():
			regressions = append(regressions, id)
		case known && !before.Good() && now.Good():
			improvements = append(improvements, id)
		case !now.Good():
			stillBad = append(stillBad, id)
		}
	}

	// A baseline case absent from this run is listed; a good one counts as a regression, so
	// emptying or dropping a case set cannot pass the gate. Removing cases on purpose needs a
	// reviewer to accept the failure (the new main run then becomes the baseline).
	var missing []string
	missingGood := 0
	for id, before := range base.Cases {
		if _, ok := cur.Cases[id]; !ok {
			missing = append(missing, id)
			if before.Good() {
				missingGood++
			}
		}
	}
	sort.Strings(missing)
	total := len(regressions) + missingGood

	var res evalrun.Result
	trust(&res, base, cur, o)
	status := "no regression"
	if total > o.Tolerance {
		status = fmt.Sprintf("**%d regression(s)**", total)
		res.Add(evalrun.Fail, fmt.Sprintf("%d regression(s), tolerance %d", total, o.Tolerance))
	} else if total > 0 {
		status = fmt.Sprintf("%d regression(s), within tolerance %d", total, o.Tolerance)
	}

	if res.Status == evalrun.Inconclusive {
		fmt.Fprintf(w, "## Chatbot evaluation: INCONCLUSIVE\n\n")
		fmt.Fprintf(w, "The comparison could not be measured, so it is not a pass (%s counted anyway):\n\n", strings.Trim(status, "*"))
		for _, r := range res.Reasons {
			fmt.Fprintf(w, "- %s\n", r)
		}
		fmt.Fprintln(w)
	} else {
		fmt.Fprintf(w, "## Chatbot evaluation: %s\n\n", status)
	}
	fmt.Fprintln(w, "| | baseline | this run |")
	fmt.Fprintln(w, "|---|---|---|")
	fmt.Fprintf(w, "| deterministic checks passed | %s | %s |\n", count(base, func(o outcome) bool { return o.DetOK }), count(cur, func(o outcome) bool { return o.DetOK }))
	fmt.Fprintf(w, "| transport failures (no answer) | %d | %d |\n", len(base.TransportFailures()), len(cur.TransportFailures()))
	fmt.Fprintf(w, "| judged fail | %d | %d |\n", tally(base, "fail"), tally(cur, "fail"))
	fmt.Fprintf(w, "| judge errors | %d | %d |\n", base.JudgeErrors, cur.JudgeErrors)
	fmt.Fprintf(w, "| good (checks passed, judge did not fail) | %s | %s |\n", count(base, outcome.Good), count(cur, outcome.Good))
	fmt.Fprintf(w, "| slowest turn per case, median | %.1f s | %.1f s |\n", medianSeconds(base), medianSeconds(cur))
	fmt.Fprintf(w, "| judge cost | $%.4f | $%.4f |\n\n", base.Cost, cur.Cost)

	section(w, "Regressions", regressions, cur)
	section(w, "Improvements", improvements, cur)
	section(w, "Still failing", stillBad, cur)
	if len(missing) > 0 {
		fmt.Fprintf(w, "### Missing from this run (%d)\n\n", len(missing))
		for _, id := range missing {
			fmt.Fprintf(w, "- `%s`: %s in the baseline\n", id, map[bool]string{true: "good", false: "not good"}[base.Cases[id].Good()])
		}
		fmt.Fprintln(w)
	}
	provenance(w, base, cur)
	return res
}

// provenance writes what each run measured, as its convo reports recorded it.
func provenance(w io.Writer, base, cur run) {
	fmt.Fprint(w, "### Provenance\n\n| | baseline | this run |\n|---|---|---|\n")
	row := func(name string, f func(*evalrun.Provenance) string) {
		cell := func(r run) string {
			var parts []string
			for _, p := range r.Provenance {
				if p == nil {
					parts = append(parts, "not recorded")
				} else {
					parts = append(parts, f(p))
				}
			}
			if len(parts) == 0 {
				return "-"
			}
			return strings.Join(parts, "<br>")
		}
		fmt.Fprintf(w, "| %s | %s | %s |\n", name, cell(base), cell(cur))
	}
	stamp := func(t time.Time) string {
		if t.IsZero() {
			return "-"
		}
		return t.UTC().Format(time.RFC3339)
	}
	row("host", func(p *evalrun.Provenance) string { return orDash(p.HostURL) })
	row("host status", func(p *evalrun.Provenance) string { return orDash(compact(p.HostStatus)) })
	row("host version", func(p *evalrun.Provenance) string { return orDash(compact(p.HostVersion)) })
	row("case file (SHA-256)", func(p *evalrun.Provenance) string {
		return fmt.Sprintf("`%s` %s", orDash(p.CaseFile), orDash(p.CaseFileSHA256))
	})
	row("convo revision", func(p *evalrun.Provenance) string { return orDash(p.ToolRevision) })
	row("started (UTC)", func(p *evalrun.Provenance) string { return stamp(p.StartedAt) })
	row("finished (UTC)", func(p *evalrun.Provenance) string { return stamp(p.FinishedAt) })
	fmt.Fprintf(w, "\nevalgate %s, %s\n", evalrun.ToolRevision(), time.Now().UTC().Format(time.RFC3339))
}

func compact(raw []byte) string {
	return strings.NewReplacer("|", "\\|", "\n", " ").Replace(strings.TrimSpace(string(raw)))
}

func orDash(s string) string {
	if s == "" {
		return "-"
	}
	return s
}

func section(w io.Writer, title string, ids []string, r run) {
	if len(ids) == 0 {
		return
	}
	fmt.Fprintf(w, "### %s (%d)\n\n", title, len(ids))
	for _, id := range ids {
		o := r.Cases[id]
		if o.Transport != "" {
			fmt.Fprintf(w, "- `%s`: no answer: %s\n", id, trim(o.Transport, 240))
			continue
		}
		judge := o.Judge
		switch {
		case o.JudgeErr:
			judge = "error"
		case judge == "":
			judge = "not run"
		}
		fmt.Fprintf(w, "- `%s`: checks %s, judge %s", id, passFail(o.DetOK), judge)
		if o.Reason != "" && o.Judge == "fail" {
			fmt.Fprintf(w, ": %s", trim(o.Reason, 240))
		}
		fmt.Fprintln(w)
	}
	fmt.Fprintln(w)
}
func count(r run, pred func(outcome) bool) string {
	n := 0
	for _, o := range r.Cases {
		if pred(o) {
			n++
		}
	}
	return fmt.Sprintf("%d/%d", n, len(r.Cases))
}

func tally(r run, verdict string) int {
	n := 0
	for _, o := range r.Cases {
		if o.Judge == verdict {
			n++
		}
	}
	return n
}

func medianSeconds(r run) float64 {
	if len(r.Cases) == 0 {
		return 0
	}
	v := make([]float64, 0, len(r.Cases))
	for _, o := range r.Cases {
		v = append(v, o.Seconds)
	}
	sort.Float64s(v)
	return v[len(v)/2]
}

func passFail(ok bool) string {
	if ok {
		return "passed"
	}
	return "failed"
}

func trim(s string, n int) string {
	s = strings.ReplaceAll(s, "\n", " ")
	if len(s) > n {
		return s[:n] + "…"
	}
	return s
}
