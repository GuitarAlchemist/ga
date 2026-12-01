package main

import (
	"math"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestMcNemar(t *testing.T) {
	cases := []struct {
		b, c int
		want float64
	}{
		{0, 0, 1},
		{3, 3, 1},
		{6, 0, 0.03125}, // 2 * 0.5^6
		{0, 6, 0.03125},
		{8, 2, 0.109375}, // 2 * (1+10+45)/1024
	}
	for _, tc := range cases {
		if got := mcNemar(tc.b, tc.c); math.Abs(got-tc.want) > 1e-9 {
			t.Errorf("mcNemar(%d,%d) = %v, want %v", tc.b, tc.c, got, tc.want)
		}
	}
}

func TestSummarize_ScoresCasesNotRuns(t *testing.T) {
	b := build{runs: map[string][]int{
		"a": {2, 2},
		"b": {2, 1}, // unstable
		"c": {0, 1},
	}}
	s := summarize(b)
	if s.Cases != 3 || s.Verdicts != 6 || s.Unstable != 1 {
		t.Fatalf("got %+v", s)
	}
	if math.Abs(s.ExactRate-0.5) > 1e-9 {
		t.Errorf("exact rate %v, want 0.5", s.ExactRate)
	}
	if math.Abs(s.MeanCorrect-8.0/6) > 1e-9 {
		t.Errorf("mean correctness %v, want %v", s.MeanCorrect, 8.0/6)
	}
	if s.CILow == nil || s.CIHigh == nil {
		t.Fatalf("no interval over %d cases", s.Cases)
	}
	if *s.CILow > s.ExactRate || *s.CIHigh < s.ExactRate || *s.CILow < 0 || *s.CIHigh > 1 {
		t.Errorf("interval %v–%v does not hold %v inside [0,1]", *s.CILow, *s.CIHigh, s.ExactRate)
	}
}

// One case has no variance to estimate: a zero-width "95% CI" would claim certainty.
func TestSummarize_OneCase_ReportsNoInterval(t *testing.T) {
	s := summarize(build{runs: map[string][]int{"a": {2}}})
	if s.CILow != nil || s.CIHigh != nil {
		t.Fatalf("interval %v–%v over one case", *s.CILow, *s.CIHigh)
	}
	var out strings.Builder
	printSummary(&out, "build", s)
	if !strings.Contains(out.String(), "CI n/a") {
		t.Errorf("summary %q does not say the interval is unavailable", out.String())
	}
}

func TestPair_CountsMajorityExactOnCommonCases(t *testing.T) {
	base := build{runs: map[string][]int{"a": {2, 2}, "b": {1, 1}, "c": {2, 1}, "gone": {2}}}
	cand := build{runs: map[string][]int{"a": {1, 1}, "b": {2, 2}, "c": {2, 2}, "new": {2}}}
	p := pair(base, cand)
	// c: base 2,1 is not a majority, so exact only now.
	if p.Common != 3 || p.Gained != 2 || p.Lost != 1 {
		t.Fatalf("got %+v", p)
	}
}

func TestLoadBuild_SkipsJudgeErrors(t *testing.T) {
	path := filepath.Join(t.TempDir(), "j.jsonl")
	content := `{"case":"a","verdict":{"correctness":2},"costUsd":0.01}
{"case":"b","err":"timeout","costUsd":0}

{"case":"a","verdict":{"correctness":1},"costUsd":0.01}
`
	if err := os.WriteFile(path, []byte(content), 0o644); err != nil {
		t.Fatal(err)
	}
	b, err := loadBuild([]string{path})
	if err != nil {
		t.Fatal(err)
	}
	if len(b.runs) != 1 || len(b.runs["a"]) != 2 {
		t.Fatalf("runs %v", b.runs)
	}
	if math.Abs(b.costUSD-0.02) > 1e-9 {
		t.Errorf("cost %v", b.costUSD)
	}
}
