package main

import (
	"bytes"
	"fmt"
	"os"
	"path/filepath"
	"reflect"
	"strings"
	"testing"

	"github.com/GuitarAlchemist/ga/Tools/chatbot-eval/internal/evalrun"
)

var sets = []string{"conversations", "sessions"}

// loadArms reads the fixture runs: testdata/<arm>-<n>/, two runs per arm.
func loadArms(t *testing.T, judged bool) (base, cand []armRun) {
	t.Helper()
	for _, arm := range []string{"base", "candidate"} {
		for i := 1; i <= 2; i++ {
			ar, err := loadArmRun(filepath.Join("testdata", fmt.Sprintf("%s-%d", arm, i)), arm, i, sets, judged)
			if err != nil {
				t.Fatal(err)
			}
			if arm == "base" {
				base = append(base, ar)
			} else {
				cand = append(cand, ar)
			}
		}
	}
	return base, cand
}

func TestLoadArmRun_CountsPerCaseFileAndJudge(t *testing.T) {
	_, cand := loadArms(t, true)
	c2 := cand[1]

	if got, want := c2.Sets, map[string]setCount{"conversations": {4, 6}, "sessions": {1, 1}}; !reflect.DeepEqual(got, want) {
		t.Errorf("sets = %v, want %v", got, want)
	}
	if c2.Run.JudgeErrors != 1 {
		t.Errorf("judge errors = %d, want 1", c2.Run.JudgeErrors)
	}
	capo := c2.Run.Cases["capo-followup"]
	if capo.VoicingsChecked != 2 || capo.VoicingsUnverified != 1 {
		t.Errorf("voicings = %d checked, %d unverified, want 2 and 1", capo.VoicingsChecked, capo.VoicingsUnverified)
	}
	if !reflect.DeepEqual(capo.Agents, []string{"skill.blues", "agent.voicing"}) {
		t.Errorf("agents = %v", capo.Agents)
	}
}

func TestCompare_FindsConsistentRegressionsOutcomeDiffsAndRoutingShifts(t *testing.T) {
	base, cand := loadArms(t, true)
	c := compare(base, cand)

	if want := []string{"judged-fail", "regressed"}; !reflect.DeepEqual(c.Regressions, want) {
		t.Errorf("regressions = %v, want %v", c.Regressions, want)
	}
	var differs []string
	for _, d := range c.Differs {
		differs = append(differs, d.ID)
	}
	// flaky fails in one candidate run only: it differs but is not a consistent regression.
	// judge-error has no verdict in the candidate, which is not a failure.
	if want := []string{"flaky", "improved", "judged-fail", "regressed"}; !reflect.DeepEqual(differs, want) {
		t.Errorf("differs = %v, want %v", differs, want)
	}
	// capo-followup keeps its outcome but its follow-up goes to another agent.
	if len(c.Shifts) != 2 || c.Shifts[0].ID != "capo-followup" || c.Shifts[1].ID != "regressed" {
		t.Fatalf("shifts = %+v, want capo-followup and regressed", c.Shifts)
	}
	if got := formatRoutes(c.Shifts[0].Cand); got != "`skill.blues > agent.voicing` (2)" {
		t.Errorf("candidate route = %s", got)
	}
}

func TestCompare_WithoutJudgeOnlyChecksCount(t *testing.T) {
	base, cand := loadArms(t, false)
	c := compare(base, cand)

	// judged-fail passes its checks everywhere; without the judge it is no regression.
	if want := []string{"regressed"}; !reflect.DeepEqual(c.Regressions, want) {
		t.Errorf("regressions = %v, want %v", c.Regressions, want)
	}
}

func TestCompare_CaseMissingFromTheCandidateIsARegression(t *testing.T) {
	good := evalrun.Outcome{DetOK: true, Judge: "pass", Agents: []string{"a"}}
	base := []armRun{{Arm: "base", Index: 1, Run: evalrun.Run{Cases: map[string]evalrun.Outcome{"gone": good}}}}
	cand := []armRun{{Arm: "candidate", Index: 1, Run: evalrun.Run{Cases: map[string]evalrun.Outcome{}}}}

	c := compare(base, cand)
	if !reflect.DeepEqual(c.Regressions, []string{"gone"}) {
		t.Fatalf("regressions = %v, want [gone]", c.Regressions)
	}
	if c.Differs[0].Note != "candidate: missing from run 1" {
		t.Errorf("note = %q", c.Differs[0].Note)
	}
	if len(c.Shifts) != 0 {
		t.Errorf("a missing case is not a routing shift: %+v", c.Shifts)
	}
}

// A dead base host used to make every base case bad, so nothing could regress: "no consistent
// regression", exit 0. The run is the one convo wrote before transport errors had their own field.
func TestDecide_DeadBaseArmIsInconclusive(t *testing.T) {
	refused := `[{"id":"c","kind":"free","ok":false,"fails":["turn 1 \"q\": HTTP 0 Post \"http://localhost:5232/api/chatbot/chat/stream\": dial tcp [::1]:5232: connect: connection refused"],"turns":[{"prompt":"q"}]}]`
	good := `[{"id":"c","kind":"free","ok":true,"turns":[{"prompt":"q","agent":"agent.theory","answer":"C E G"}]}]`
	out := t.TempDir()
	load := func(arm, content string) []armRun {
		dir := filepath.Join(out, arm+"-1")
		if err := os.Mkdir(dir, 0o755); err != nil {
			t.Fatal(err)
		}
		if err := os.WriteFile(filepath.Join(dir, "conversations.json"), []byte(content), 0o644); err != nil {
			t.Fatal(err)
		}
		ar, err := loadArmRun(dir, arm, 1, []string{"conversations"}, false)
		if err != nil {
			t.Fatal(err)
		}
		return []armRun{ar}
	}
	base, cand := load("base", refused), load("candidate", good)

	res := decide(base, cand, compare(base, cand))
	if res.ExitCode() != 2 {
		t.Fatalf("exit %d (%v), want 2 (INCONCLUSIVE): the base arm could not be measured", res.ExitCode(), res.Reasons)
	}
	var s bytes.Buffer
	writeSummary(&s, header{BaseURL: "http://a", CandURL: "http://b", CaseFiles: []string{"conversations.yaml"}, Out: out}, []string{"conversations"}, base, cand, compare(base, cand))
	if !strings.Contains(s.String(), "INCONCLUSIVE") {
		t.Errorf("summary must say INCONCLUSIVE:\n%s", s.String())
	}
}

func TestWriteSummary(t *testing.T) {
	base, cand := loadArms(t, true)
	var out bytes.Buffer
	writeSummary(&out, header{"http://a", "http://b", []string{"conversations.yaml", "sessions.yaml"}, "ab", true}, sets, base, cand, compare(base, cand))
	s := out.String()

	for _, want := range []string{
		"## Chatbot A/B: **2 consistent regression(s)**",
		"2 run(s) per arm, judged",
		" by abrun ",
		"| arm | run | conversations | sessions | judge pass/fail/error | diagrams checked/unverified | judge cost |",
		"| base | 1 | 5/6 | 1/1 | 7/0/0 | 2/0 | $0.0035 |",
		"| candidate | 2 | 4/6 | 1/1 | 5/1/1 | 2/1 | $0.0030 |",
		"### Outcome differs between arms (4)",
		"- `flaky`: base 2/2, candidate 1/2; candidate: checks failed: answer 10 chars < 50",
		"- `improved`: base 0/2, candidate 2/2; base: checks failed: missing \"Bb\"",
		"- `judged-fail`: base 2/2, candidate 0/2 **consistent regression**; candidate: judge fail: wrong interval",
		"- `regressed`: base 2/2, candidate 0/2 **consistent regression**; candidate: checks failed: answered by agent.voicing",
		"### Routing shifts (2)",
		"- `capo-followup`: base `skill.blues > skill.capo` (2); candidate `skill.blues > agent.voicing` (2)",
		"- `regressed`: base `agent.theory` (2); candidate `agent.voicing` (2)",
	} {
		if !strings.Contains(s, want) {
			t.Errorf("summary lacks %q:\n%s", want, s)
		}
	}
}

func TestWriteSummary_NoJudgeNoDifferences(t *testing.T) {
	base, _ := loadArms(t, false)
	var out bytes.Buffer
	writeSummary(&out, header{"http://a", "http://a", []string{"c.yaml"}, "ab", false}, sets, base, base, compare(base, base))
	s := out.String()

	for _, want := range []string{"## Chatbot A/B: no consistent regression", "not judged", "| base | 1 | 5/6 | 1/1 | - | 2/0 | - |", "### Outcome differs between arms (0)\n\nNone.", "### Routing shifts (0)\n\nNone."} {
		if !strings.Contains(s, want) {
			t.Errorf("summary lacks %q:\n%s", want, s)
		}
	}
}

func TestPlayRun_RefusesADirectoryThatAlreadyExists(t *testing.T) {
	out := t.TempDir()
	if err := os.Mkdir(filepath.Join(out, "base-1"), 0o755); err != nil {
		t.Fatal(err)
	}
	o := options{out: out, bin: t.TempDir(), caseFiles: []string{"x.yaml"}}

	if _, err := playRun(o, "base", "http://localhost:1", 1, []string{"x"}); err == nil || !strings.Contains(err.Error(), "choose a new -out") {
		t.Fatalf("err = %v, want a refusal to reuse base-1", err)
	}
}

// -bin . must run ./convo, not a convo found on PATH: exec.Command looks a bare name up on PATH.
func TestValidate_MakesTheBinaryDirectoryAbsolute(t *testing.T) {
	dir := t.TempDir()
	if err := os.WriteFile(toolPath(dir, "convo"), nil, 0o755); err != nil {
		t.Fatal(err)
	}
	cases := filepath.Join(dir, "x.yaml")
	if err := os.WriteFile(cases, nil, 0o644); err != nil {
		t.Fatal(err)
	}
	t.Chdir(dir)
	o := options{baseURL: "http://b", candURL: "http://c", caseFiles: []string{cases}, runs: 1, bin: "."}

	if err := o.validate(); err != nil {
		t.Fatal(err)
	}
	if !filepath.IsAbs(o.bin) {
		t.Fatalf("bin = %q, want an absolute path", o.bin)
	}
}
