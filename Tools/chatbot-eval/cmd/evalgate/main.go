// evalgate compares a chatbot evaluation run with a baseline run and fails on regressions.
//
// A case is good when the deterministic checks of convo passed and the LLM judge did not
// fail it (a judge error counts as no verdict, not as a failure). A regression is a case that
// was good in the baseline and is not good now; an improvement is the reverse. The summary
// is Markdown, written for a pull-request comment.
//
//	evalgate -base-convo b1.json,b2.json -base-judge base.jsonl \
//	         -convo c1.json,c2.json -judge cur.jsonl [-tolerance 0] [-summary out.md]
//
// Exit codes: 0 no regression beyond -tolerance, 1 regressions, 2 bad input.
package main

import (
	"flag"
	"fmt"
	"io"
	"os"
	"sort"
	"strings"

	"github.com/GuitarAlchemist/ga/Tools/chatbot-eval/internal/evalrun"
)

// outcome is one case of one run; run is every case of one run.
type (
	outcome = evalrun.Outcome
	run     = evalrun.Run
)

func main() {
	baseConvo := flag.String("base-convo", "", "comma-separated convo JSON files of the baseline")
	baseJudge := flag.String("base-judge", "", "judge JSONL of the baseline")
	curConvo := flag.String("convo", "", "comma-separated convo JSON files of this run")
	curJudge := flag.String("judge", "", "judge JSONL of this run")
	tolerance := flag.Int("tolerance", 0, "regressions allowed before failing")
	summaryPath := flag.String("summary", "", "write the Markdown summary here (default stdout)")
	flag.Parse()

	if *baseConvo == "" || *curConvo == "" {
		fmt.Fprintln(os.Stderr, "usage: evalgate -base-convo ... -convo ... [-base-judge ...] [-judge ...]")
		os.Exit(2)
	}
	base, err := evalrun.Load(strings.Split(*baseConvo, ","), *baseJudge)
	if err != nil {
		fmt.Fprintln(os.Stderr, "baseline:", err)
		os.Exit(2)
	}
	cur, err := evalrun.Load(strings.Split(*curConvo, ","), *curJudge)
	if err != nil {
		fmt.Fprintln(os.Stderr, "current:", err)
		os.Exit(2)
	}

	var out io.Writer = os.Stdout
	if *summaryPath != "" {
		f, err := os.Create(*summaryPath)
		if err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(2)
		}
		defer f.Close()
		out = f
	}

	regressions := report(out, base, cur, *tolerance)
	if regressions > *tolerance {
		os.Exit(1)
	}
}

// report writes the summary and returns the number of regressions.
func report(w io.Writer, base, cur run, tolerance int) int {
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

	status := "no regression"
	if total > tolerance {
		status = fmt.Sprintf("**%d regression(s)**", total)
	} else if total > 0 {
		status = fmt.Sprintf("%d regression(s), within tolerance %d", total, tolerance)
	}

	fmt.Fprintf(w, "## Chatbot evaluation: %s\n\n", status)
	fmt.Fprintln(w, "| | baseline | this run |")
	fmt.Fprintln(w, "|---|---|---|")
	fmt.Fprintf(w, "| deterministic checks passed | %s | %s |\n", count(base, func(o outcome) bool { return o.DetOK }), count(cur, func(o outcome) bool { return o.DetOK }))
	fmt.Fprintf(w, "| judged fail | %d | %d |\n", tally(base, "fail"), tally(cur, "fail"))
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
	return total
}

func section(w io.Writer, title string, ids []string, r run) {
	if len(ids) == 0 {
		return
	}
	fmt.Fprintf(w, "### %s (%d)\n\n", title, len(ids))
	for _, id := range ids {
		o := r.Cases[id]
		judge := o.Judge
		if judge == "" {
			judge = "no verdict"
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
