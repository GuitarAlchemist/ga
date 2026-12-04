package main

import (
	"bytes"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func runOf(cases map[string]outcome) run { return run{Cases: cases} }

func TestReport_CountsRegressionsAndImprovements(t *testing.T) {
	base := runOf(map[string]outcome{
		"kept":      {DetOK: true, Judge: "pass"},
		"regressed": {DetOK: true, Judge: "pass"},
		"fixed":     {DetOK: true, Judge: "fail"},
		"judged":    {DetOK: true, Judge: "pass"},
		"broken":    {DetOK: false},
	})
	cur := runOf(map[string]outcome{
		"kept":      {DetOK: true, Judge: "pass"},
		"regressed": {DetOK: false, Judge: "pass"},
		"fixed":     {DetOK: true, Judge: "pass"},
		"judged":    {DetOK: true, Judge: "fail", Reason: "wrong interval"},
		"broken":    {DetOK: false},
	})

	var out bytes.Buffer
	res := report(&out, base, cur, options{})

	if res.ExitCode() != 1 {
		t.Fatalf("exit %d (%v), want 1 (FAIL): two regressions, deterministic and judge", res.ExitCode(), res.Reasons)
	}
	s := out.String()
	for _, want := range []string{"**2 regression(s)**", "`regressed`", "`judged`", "wrong interval", "### Improvements (1)", "`fixed`", "### Still failing (1)", "`broken`"} {
		if !strings.Contains(s, want) {
			t.Errorf("summary lacks %q:\n%s", want, s)
		}
	}
}

func TestReport_GoodBaselineCaseMissingFromTheRunIsARegression(t *testing.T) {
	base := runOf(map[string]outcome{
		"dropped":     {DetOK: true, Judge: "pass"},
		"dropped-bad": {DetOK: false},
		"kept":        {DetOK: true, Judge: "pass"},
	})
	cur := runOf(map[string]outcome{"kept": {DetOK: true, Judge: "pass"}})

	var out bytes.Buffer
	if res := report(&out, base, cur, options{}); res.ExitCode() != 1 {
		t.Fatalf("exit %d (%v), want 1: a good case that vanished must not pass the gate", res.ExitCode(), res.Reasons)
	}
	for _, want := range []string{"**1 regression(s)**", "### Missing from this run (2)", "`dropped`", "`dropped-bad`"} {
		if !strings.Contains(out.String(), want) {
			t.Errorf("summary lacks %q:\n%s", want, out.String())
		}
	}
}

func TestReport_ToleranceIsReported(t *testing.T) {
	base := runOf(map[string]outcome{"c": {DetOK: true}})
	cur := runOf(map[string]outcome{"c": {DetOK: false}})

	var out bytes.Buffer
	if res := report(&out, base, cur, options{Tolerance: 1}); res.ExitCode() != 0 {
		t.Fatalf("exit %d (%v), want 0 within tolerance", res.ExitCode(), res.Reasons)
	}
	if !strings.Contains(out.String(), "within tolerance 1") {
		t.Errorf("summary should say the regression is within tolerance:\n%s", out.String())
	}
}

// --- failure modes, through the command line and files, as CI runs it ---

const (
	goodCase  = `{"id":"c","kind":"free","ok":true,"turns":[{"prompt":"q","agent":"agent.theory","answer":"C E G"}]}`
	goodCase2 = `{"id":"d","kind":"free","ok":true,"turns":[{"prompt":"q","agent":"agent.theory","answer":"D F# A"}]}`
	goodCase3 = `{"id":"e","kind":"free","ok":true,"turns":[{"prompt":"q","agent":"agent.theory","answer":"E G# B"}]}`
	// What convo wrote before transport errors had their own field: a refused connection.
	refusedCase = `{"id":"c","kind":"free","ok":false,"fails":["turn 1 \"q\": HTTP 0 Post \"http://127.0.0.1:9/api/chatbot/chat\": dial tcp 127.0.0.1:9: connect: connection refused"],"turns":[{"prompt":"q"}]}`
	passVerdict = `{"case":"c","verdict":{"verdict":"pass","reason":"ok"}}`
)

type gateRun struct {
	code    int
	summary string
	stderr  string
}

// gateFiles writes the named files into a temp dir and runs evalgate on them; args name files by
// their key, which is replaced by its path.
func gateFiles(t *testing.T, files map[string]string, args ...string) gateRun {
	t.Helper()
	dir := t.TempDir()
	for name, content := range files {
		if err := os.WriteFile(filepath.Join(dir, name), []byte(content), 0o644); err != nil {
			t.Fatal(err)
		}
	}
	summary := filepath.Join(dir, "summary.md")
	full := []string{"-summary", summary}
	for _, a := range args {
		if _, ok := files[strings.Split(a, ",")[0]]; ok {
			parts := strings.Split(a, ",")
			for i := range parts {
				parts[i] = filepath.Join(dir, parts[i])
			}
			a = strings.Join(parts, ",")
		} else if strings.HasSuffix(a, ".json") || strings.HasSuffix(a, ".jsonl") {
			a = filepath.Join(dir, a) // a file the test did not write: missing on purpose
		}
		full = append(full, a)
	}
	var stdout, stderr bytes.Buffer
	code := gate(full, &stdout, &stderr)
	s, _ := os.ReadFile(summary)
	return gateRun{code, string(s), stderr.String()}
}

func TestReport_JudgeErrorIsInconclusiveNotARegression(t *testing.T) {
	g := gateFiles(t, map[string]string{
		"base.json": "[" + goodCase + "]", "base.jsonl": passVerdict,
		"cur.json": "[" + goodCase + "]", "cur.jsonl": `{"case":"c","err":"POST /v1/messages: 401 Unauthorized"}`,
	}, "-base-convo", "base.json", "-base-judge", "base.jsonl", "-convo", "cur.json", "-judge", "cur.jsonl")

	if g.code != 2 {
		t.Fatalf("exit %d, want 2 (INCONCLUSIVE): a judge error means the case was not judged\n%s%s", g.code, g.stderr, g.summary)
	}
	if strings.Contains(g.summary, "**1 regression(s)**") {
		t.Errorf("a judge error is not a regression either:\n%s", g.summary)
	}
	if !strings.Contains(g.summary, "| judge errors | 0 | 1 |") {
		t.Errorf("summary must count the judge errors:\n%s", g.summary)
	}
}

func TestReport_UppercaseFailVerdictIsAFailure(t *testing.T) {
	g := gateFiles(t, map[string]string{
		"base.json": "[" + goodCase + "]", "base.jsonl": passVerdict,
		"cur.json": "[" + goodCase + "]", "cur.jsonl": `{"case":"c","verdict":{"verdict":"FAIL","reason":"wrong third"}}`,
	}, "-base-convo", "base.json", "-base-judge", "base.jsonl", "-convo", "cur.json", "-judge", "cur.jsonl")

	if g.code != 1 {
		t.Fatalf("exit %d, want 1 (FAIL): verdicts are case-insensitive\n%s%s", g.code, g.stderr, g.summary)
	}
}

func TestReport_UnknownVerdictIsInconclusive(t *testing.T) {
	g := gateFiles(t, map[string]string{
		"base.json": "[" + goodCase + "]", "base.jsonl": passVerdict,
		"cur.json": "[" + goodCase + "]", "cur.jsonl": `{"case":"c","verdict":{"verdict":"mostly fine"}}`,
	}, "-base-convo", "base.json", "-base-judge", "base.jsonl", "-convo", "cur.json", "-judge", "cur.jsonl")

	if g.code != 2 {
		t.Fatalf("exit %d, want 2 (INCONCLUSIVE): a verdict outside pass|fail is a judge error\n%s%s", g.code, g.stderr, g.summary)
	}
}

func TestReport_CaseWithoutJudgeRecordIsInconclusive(t *testing.T) {
	g := gateFiles(t, map[string]string{
		"base.json": "[" + goodCase + "]", "base.jsonl": passVerdict,
		"cur.json": "[" + goodCase + "]", "cur.jsonl": "",
	}, "-base-convo", "base.json", "-base-judge", "base.jsonl", "-convo", "cur.json", "-judge", "cur.jsonl")

	if g.code != 2 {
		t.Fatalf("exit %d, want 2 (INCONCLUSIVE): an empty judge file judged nothing\n%s%s", g.code, g.stderr, g.summary)
	}
}

func TestReport_NullOrEmptyBaselineIsInconclusive(t *testing.T) {
	for _, base := range []string{"null", "[]"} {
		t.Run(base, func(t *testing.T) {
			g := gateFiles(t, map[string]string{"base.json": base, "cur.json": "[" + goodCase + "]"},
				"-base-convo", "base.json", "-convo", "cur.json")
			if g.code != 2 {
				t.Fatalf("exit %d, want 2 (INCONCLUSIVE): an empty baseline cannot show a regression\n%s%s", g.code, g.stderr, g.summary)
			}
		})
	}
}

func TestReport_EmptyRunIsInconclusive(t *testing.T) {
	for _, cur := range []string{"null", "[]"} {
		t.Run(cur, func(t *testing.T) {
			g := gateFiles(t, map[string]string{"base.json": "[" + goodCase + "]", "cur.json": cur},
				"-base-convo", "base.json", "-convo", "cur.json")
			if g.code != 2 {
				t.Fatalf("exit %d, want 2 (INCONCLUSIVE): a run with no case measured nothing\n%s%s", g.code, g.stderr, g.summary)
			}
		})
	}
}

func TestReport_MissingRunReportIsInconclusive(t *testing.T) {
	g := gateFiles(t, map[string]string{"base.json": "[" + goodCase + "]"},
		"-base-convo", "base.json", "-convo", "absent.json")
	if g.code != 2 || !strings.Contains(g.stderr, "INCONCLUSIVE") {
		t.Fatalf("exit %d, want 2 and an INCONCLUSIVE message for a missing report:\n%s", g.code, g.stderr)
	}
}

func TestReport_ThinBaselineIsInconclusive(t *testing.T) {
	g := gateFiles(t, map[string]string{
		"base.json": "[" + goodCase + "]",
		"cur.json":  "[" + goodCase + "," + goodCase2 + "," + goodCase3 + "]",
	}, "-base-convo", "base.json", "-convo", "cur.json")

	if g.code != 2 {
		t.Fatalf("exit %d, want 2 (INCONCLUSIVE): the baseline holds 1 case, the run 3\n%s%s", g.code, g.stderr, g.summary)
	}
}

func TestReport_TransportFailureInTheRunIsInconclusive(t *testing.T) {
	g := gateFiles(t, map[string]string{"base.json": "[" + goodCase + "]", "cur.json": "[" + refusedCase + "]"},
		"-base-convo", "base.json", "-convo", "cur.json")

	if g.code != 2 {
		t.Fatalf("exit %d, want 2 (INCONCLUSIVE): a refused connection is not a regression\n%s%s", g.code, g.stderr, g.summary)
	}
}

func TestReport_TransportBrokenBaselineIsInconclusive(t *testing.T) {
	g := gateFiles(t, map[string]string{"base.json": "[" + refusedCase + "]", "cur.json": "[" + goodCase + "]"},
		"-base-convo", "base.json", "-convo", "cur.json")

	if g.code != 2 {
		t.Fatalf("exit %d, want 2 (INCONCLUSIVE): the baseline itself could not measure\n%s%s", g.code, g.stderr, g.summary)
	}
}

func TestReport_DuplicateCaseIdIsInconclusive(t *testing.T) {
	bad := strings.Replace(goodCase, `"ok":true`, `"ok":false`, 1)
	g := gateFiles(t, map[string]string{
		"base.json": "[" + goodCase + "]",
		"a.json":    "[" + bad + "]", "b.json": "[" + goodCase + "]",
	}, "-base-convo", "base.json", "-convo", "a.json,b.json")

	if g.code != 2 {
		t.Fatalf("exit %d, want 2 (INCONCLUSIVE): a failing case must not hide behind a passing one with the same id\n%s%s", g.code, g.stderr, g.summary)
	}
}

func TestReport_CaseFileCaseMissingFromTheRunIsInconclusive(t *testing.T) {
	g := gateFiles(t, map[string]string{
		"base.json":  "[" + goodCase + "]",
		"cur.json":   "[" + goodCase + "]",
		"cases.yaml": "- id: c\n  turns: [q]\n- id: forgotten\n  turns: [q]\n",
	}, "-base-convo", "base.json", "-convo", "cur.json", "-cases", "cases.yaml")

	if g.code != 2 || !strings.Contains(g.stderr+g.summary, "forgotten") {
		t.Fatalf("exit %d, want 2 (INCONCLUSIVE) naming the case the run lacks\n%s%s", g.code, g.stderr, g.summary)
	}
}

func TestReport_RunShorterThanItsCaseFileIsInconclusive(t *testing.T) {
	prov := `"provenance":{"hostUrl":"http://h","caseFile":"cases.yaml","caseFileSha256":"aa","casesDeclared":2}`
	g := gateFiles(t, map[string]string{
		"base.json": `{` + prov + `,"cases":[` + goodCase + `,` + goodCase2 + `]}`,
		"cur.json":  `{` + prov + `,"cases":[` + goodCase + `]}`,
	}, "-base-convo", "base.json", "-convo", "cur.json")

	if g.code != 2 || !strings.Contains(g.summary, "case files declare 2") {
		t.Fatalf("exit %d, want 2 (INCONCLUSIVE): the run holds 1 of the 2 cases its case file declares\n%s%s", g.code, g.stderr, g.summary)
	}
}

func TestReport_SummaryRecordsProvenance(t *testing.T) {
	prov := func(host, sha string) string {
		return `"provenance":{"tool":"convo","toolRevision":"abc123","hostUrl":"` + host + `","hostStatus":{"isAvailable":true},` +
			`"caseFile":"cases/conversations.yaml","caseFileSha256":"` + sha + `","casesDeclared":1,"startedAt":"2026-12-01T10:00:00Z","finishedAt":"2026-12-01T10:05:00Z"}`
	}
	g := gateFiles(t, map[string]string{
		"base.json": `{` + prov("http://base:5232", "1111") + `,"cases":[` + goodCase + `]}`,
		"cur.json":  `{` + prov("http://cur:5232", "2222") + `,"cases":[` + goodCase + `]}`,
	}, "-base-convo", "base.json", "-convo", "cur.json")

	if g.code != 0 {
		t.Fatalf("exit %d, want 0\n%s%s", g.code, g.stderr, g.summary)
	}
	for _, want := range []string{"http://base:5232", "http://cur:5232", "1111", "2222", "2026-12-01T10:00:00Z", "abc123", "### Provenance"} {
		if !strings.Contains(g.summary, want) {
			t.Errorf("summary lacks %q:\n%s", want, g.summary)
		}
	}
}
