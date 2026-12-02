package evalrun

import (
	"os"
	"path/filepath"
	"testing"
)

func write(t *testing.T, dir, name, content string) string {
	t.Helper()
	p := filepath.Join(dir, name)
	if err := os.WriteFile(p, []byte(content), 0o644); err != nil {
		t.Fatal(err)
	}
	return p
}

const goodC = `{"id":"c","ok":true,"turns":[{"agent":"a"}]}`

func TestLoad_DuplicateIdAcrossFilesIsAnError(t *testing.T) {
	dir := t.TempDir()
	a := write(t, dir, "a.json", `[{"id":"c","ok":false,"fails":["missing \"E\""]}]`)
	b := write(t, dir, "b.json", "["+goodC+"]")

	if _, err := Load([]string{a, b}, ""); err == nil {
		t.Fatal("a failing case must not hide behind a passing case with the same id")
	}
}

func TestAddJudge_VerdictsAreValidatedCaseInsensitively(t *testing.T) {
	dir := t.TempDir()
	convo := write(t, dir, "c.json", `[{"id":"upper","ok":true},{"id":"odd","ok":true},{"id":"unjudged","ok":true},{"id":"ok","ok":true}]`)
	judge := write(t, dir, "j.jsonl",
		`{"case":"upper","verdict":{"verdict":"FAIL","reason":"wrong third"}}`+"\n"+
			`{"case":"odd","verdict":{"verdict":"mostly fine"}}`+"\n"+
			`not json at all`+"\n"+
			`{"case":"ok","verdict":{"verdict":"Pass"}}`+"\n")

	r, err := Load([]string{convo}, judge)
	if err != nil {
		t.Fatal(err)
	}
	if r.Cases["upper"].Good() {
		t.Error(`"FAIL" is a failing verdict`)
	}
	if !r.Cases["ok"].Good() || r.Cases["ok"].Judge != "pass" {
		t.Errorf(`"Pass" is a passing verdict: %+v`, r.Cases["ok"])
	}
	// odd: unknown verdict; unjudged: no record; one unreadable line.
	if r.JudgeErrors != 3 {
		t.Errorf("judge errors = %d, want 3 (unknown verdict, missing record, unreadable line)", r.JudgeErrors)
	}
}
