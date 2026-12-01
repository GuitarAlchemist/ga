// evalscore turns judge verdicts into a score with its uncertainty, and compares two builds.
//
// A case is exact in a run when the judge gave it correctness 2. With several runs per build,
// a case's score is its share of exact runs, and the build's exact rate is the mean over cases,
// with a 95% interval from the spread across cases (runs of one case are not independent).
// Unstable cases are those whose runs disagree, the judge's own noise.
//
// With -base-judge, the builds are paired by case: a case counts as exact when most of its
// runs are, and the exact McNemar test on the discordant cases says whether the change is
// more than noise.
//
//	evalscore -judge c1.jsonl,c2.jsonl [-convo c1.json,c2.json] \
//	          [-base-judge b1.jsonl,b2.jsonl] [-label name] [-trend state/quality/chatbot-eval/trend.jsonl]
//
// Exit codes: 0 report written, 2 bad input.
package main

import (
	"bufio"
	"encoding/json"
	"flag"
	"fmt"
	"io"
	"math"
	"os"
	"sort"
	"strings"
	"time"
)

type judgeRecord struct {
	Case    string `json:"case"`
	Verdict *struct {
		Correctness int `json:"correctness"`
	} `json:"verdict"`
	CostUSD float64 `json:"costUsd"`
}

type convoCase struct {
	ID    string `json:"id"`
	Turns []struct {
		Agent string `json:"agent"`
	} `json:"turns"`
}

// build is the verdicts of one build: case id to the correctness of each run.
type build struct {
	runs    map[string][]int
	costUSD float64
}

// Summary is one build's score; it is also the trend line.
type Summary struct {
	Date        string   `json:"date"`
	Label       string   `json:"label,omitempty"`
	Cases       int      `json:"cases"`
	Verdicts    int      `json:"verdicts"`
	ExactRate   float64  `json:"exactRate"`
	CILow       *float64 `json:"ciLow,omitempty"` // nil under two cases: no variance to estimate
	CIHigh      *float64 `json:"ciHigh,omitempty"`
	MeanCorrect float64  `json:"meanCorrectness"`
	Unstable    int      `json:"unstableCases"`
	SkillShare  float64  `json:"skillTurnShare,omitempty"`
	CostUSD     float64  `json:"judgeCostUsd"`
}

// Paired is the comparison of a candidate with a base on their common cases.
type Paired struct {
	Common   int     // cases with verdicts in both builds
	Gained   int     // not exact in base, exact now
	Lost     int     // exact in base, not exact now
	PValue   float64 // two-sided exact McNemar
	BaseRate float64
	CandRate float64
}

func main() {
	judge := flag.String("judge", "", "comma-separated judge .jsonl files of the build")
	convo := flag.String("convo", "", "comma-separated convo .json files of the build (for the skill share)")
	baseJudge := flag.String("base-judge", "", "comma-separated judge .jsonl files of the base build")
	label := flag.String("label", "", "name of the build in the trend")
	trend := flag.String("trend", "", "append the summary as one JSON line to this file")
	flag.Parse()
	if *judge == "" {
		fmt.Fprintln(os.Stderr, "evalscore: -judge is required")
		os.Exit(2)
	}

	cand, err := loadBuild(split(*judge))
	if err != nil {
		fmt.Fprintln(os.Stderr, "evalscore:", err)
		os.Exit(2)
	}
	s := summarize(cand)
	s.Label = *label
	s.Date = time.Now().UTC().Format("2006-01-02")
	if *convo != "" {
		share, err := skillShare(split(*convo))
		if err != nil {
			fmt.Fprintln(os.Stderr, "evalscore:", err)
			os.Exit(2)
		}
		s.SkillShare = share
	}
	printSummary(os.Stdout, "build", s)

	if *baseJudge != "" {
		base, err := loadBuild(split(*baseJudge))
		if err != nil {
			fmt.Fprintln(os.Stderr, "evalscore:", err)
			os.Exit(2)
		}
		printSummary(os.Stdout, "base", summarize(base))
		p := pair(base, cand)
		fmt.Printf("\npaired on %d cases: exact %.0f%% -> %.0f%%, gained %d, lost %d, McNemar p=%.3f\n",
			p.Common, 100*p.BaseRate, 100*p.CandRate, p.Gained, p.Lost, p.PValue)
		if p.PValue >= 0.05 {
			fmt.Println("not significant at 0.05: the difference is within the judge's noise")
		}
	}

	if *trend != "" {
		line, _ := json.Marshal(s)
		f, err := os.OpenFile(*trend, os.O_APPEND|os.O_CREATE|os.O_WRONLY, 0o644)
		if err != nil {
			fmt.Fprintln(os.Stderr, "evalscore:", err)
			os.Exit(2)
		}
		defer f.Close()
		fmt.Fprintln(f, string(line))
	}
}

func split(list string) []string {
	var out []string
	for _, p := range strings.Split(list, ",") {
		if p = strings.TrimSpace(p); p != "" {
			out = append(out, p)
		}
	}
	return out
}

// loadBuild reads judge files; a record without a verdict (a judge error) is not a run.
func loadBuild(paths []string) (build, error) {
	b := build{runs: map[string][]int{}}
	for _, path := range paths {
		f, err := os.Open(path)
		if err != nil {
			return b, err
		}
		sc := bufio.NewScanner(f)
		sc.Buffer(make([]byte, 1<<20), 1<<26)
		for sc.Scan() {
			line := strings.TrimSpace(sc.Text())
			if line == "" {
				continue
			}
			var r judgeRecord
			if err := json.Unmarshal([]byte(line), &r); err != nil {
				f.Close()
				return b, fmt.Errorf("%s: %w", path, err)
			}
			b.costUSD += r.CostUSD
			if r.Verdict != nil && r.Case != "" {
				b.runs[r.Case] = append(b.runs[r.Case], r.Verdict.Correctness)
			}
		}
		f.Close()
		if err := sc.Err(); err != nil {
			return b, fmt.Errorf("%s: %w", path, err)
		}
	}
	if len(b.runs) == 0 {
		return b, fmt.Errorf("no verdict in %s", strings.Join(paths, ", "))
	}
	return b, nil
}

func exactShare(runs []int) float64 {
	exact := 0
	for _, c := range runs {
		if c == 2 {
			exact++
		}
	}
	return float64(exact) / float64(len(runs))
}

func summarize(b build) Summary {
	var scores []float64
	s := Summary{Cases: len(b.runs), CostUSD: math.Round(b.costUSD*10000) / 10000}
	sumCorrect := 0
	for _, runs := range b.runs {
		scores = append(scores, exactShare(runs))
		s.Verdicts += len(runs)
		for _, c := range runs {
			sumCorrect += c
		}
		if sc := exactShare(runs); sc > 0 && sc < 1 {
			s.Unstable++
		}
	}
	var lo, hi float64
	var ok bool
	s.ExactRate, lo, hi, ok = meanCI(scores)
	if ok {
		s.CILow, s.CIHigh = &lo, &hi
	}
	s.MeanCorrect = float64(sumCorrect) / float64(s.Verdicts)
	return s
}

// meanCI is the mean of xs with a normal 95% interval, clipped to [0, 1]. Under two cases
// there is no variance to estimate, so ok is false and the interval is not reported.
func meanCI(xs []float64) (mean, lo, hi float64, ok bool) {
	n := float64(len(xs))
	for _, x := range xs {
		mean += x
	}
	if n > 0 {
		mean /= n
	}
	if len(xs) < 2 {
		return mean, 0, 0, false
	}
	var ss float64
	for _, x := range xs {
		ss += (x - mean) * (x - mean)
	}
	half := 1.96 * math.Sqrt(ss/(n-1)) / math.Sqrt(n)
	return mean, math.Max(0, mean-half), math.Min(1, mean+half), true
}

func pair(base, cand build) Paired {
	var p Paired
	ids := make([]string, 0, len(cand.runs))
	for id := range cand.runs {
		if _, ok := base.runs[id]; ok {
			ids = append(ids, id)
		}
	}
	sort.Strings(ids)
	baseExact, candExact := 0, 0
	for _, id := range ids {
		b, c := exactShare(base.runs[id]) > 0.5, exactShare(cand.runs[id]) > 0.5
		if b {
			baseExact++
		}
		if c {
			candExact++
		}
		switch {
		case b && !c:
			p.Lost++
		case !b && c:
			p.Gained++
		}
	}
	p.Common = len(ids)
	if p.Common > 0 {
		p.BaseRate = float64(baseExact) / float64(p.Common)
		p.CandRate = float64(candExact) / float64(p.Common)
	}
	p.PValue = mcNemar(p.Gained, p.Lost)
	return p
}

// mcNemar is the two-sided exact McNemar p-value: the binomial test of the smaller count
// of discordant pairs against half of all of them.
func mcNemar(b, c int) float64 {
	n := b + c
	if n == 0 {
		return 1
	}
	k := min(b, c)
	tail := 0.0
	for i := 0; i <= k; i++ {
		tail += math.Exp(logChoose(n, i) - float64(n)*math.Ln2)
	}
	return math.Min(1, 2*tail)
}

func logChoose(n, k int) float64 {
	a, _ := math.Lgamma(float64(n + 1))
	b, _ := math.Lgamma(float64(k + 1))
	c, _ := math.Lgamma(float64(n - k + 1))
	return a - b - c
}

// skillShare is the share of turns answered by a deterministic skill (agent "skill.*").
func skillShare(paths []string) (float64, error) {
	skill, total := 0, 0
	for _, path := range paths {
		raw, err := os.ReadFile(path)
		if err != nil {
			return 0, err
		}
		var cases []convoCase
		if err := json.Unmarshal(raw, &cases); err != nil {
			return 0, fmt.Errorf("%s: %w", path, err)
		}
		for _, c := range cases {
			for _, t := range c.Turns {
				total++
				if strings.HasPrefix(t.Agent, "skill.") {
					skill++
				}
			}
		}
	}
	if total == 0 {
		return 0, nil
	}
	return float64(skill) / float64(total), nil
}

func printSummary(w io.Writer, name string, s Summary) {
	ci := "95% CI n/a: fewer than two cases"
	if s.CILow != nil && s.CIHigh != nil {
		ci = fmt.Sprintf("95%% CI %.0f–%.0f%%", 100**s.CILow, 100**s.CIHigh)
	}
	fmt.Fprintf(w, "%s: exact %.0f%% (%s) over %d cases, %d verdicts; mean correctness %.2f/2; %d unstable cases",
		name, 100*s.ExactRate, ci, s.Cases, s.Verdicts, s.MeanCorrect, s.Unstable)
	if s.SkillShare > 0 {
		fmt.Fprintf(w, "; %.0f%% of turns by a skill", 100*s.SkillShare)
	}
	fmt.Fprintln(w)
}
