package main

import (
	"bufio"
	"bytes"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

const convoOut = `[{"id":"c","kind":"free","ok":true,"turns":[{"prompt":"Notes of C major?","agent":"agent.theory","answer":"C E G"}]}]`

// fakeAnthropic stands in for the Messages API; no request leaves the machine.
func fakeAnthropic(t *testing.T, h http.HandlerFunc) {
	t.Helper()
	srv := httptest.NewServer(h)
	t.Cleanup(srv.Close)
	t.Setenv("ANTHROPIC_BASE_URL", srv.URL)
	t.Setenv("GA_ANTHROPIC_API_KEY", "test-key-not-real")
	t.Setenv("GA_ANTHROPIC_WORKSPACE_ID", "")
}

// streamText answers a streaming Messages call with one text block.
func streamText(text string) http.HandlerFunc {
	return func(w http.ResponseWriter, _ *http.Request) {
		w.Header().Set("Content-Type", "text/event-stream")
		delta, _ := json.Marshal(text)
		for _, ev := range []string{
			`{"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":10,"output_tokens":1}}}`,
			`{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}`,
			`{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":` + string(delta) + `}}`,
			`{"type":"content_block_stop","index":0}`,
			`{"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":20}}`,
			`{"type":"message_stop"}`,
		} {
			var typ struct{ Type string }
			_ = json.Unmarshal([]byte(ev), &typ)
			fmt.Fprintf(w, "event: %s\ndata: %s\n\n", typ.Type, ev)
		}
	}
}

func judgeOnce(t *testing.T) (int, string, []map[string]any) {
	t.Helper()
	dir := t.TempDir()
	in, out := filepath.Join(dir, "conversations.json"), filepath.Join(dir, "judge.jsonl")
	if err := os.WriteFile(in, []byte(convoOut), 0o644); err != nil {
		t.Fatal(err)
	}
	var log bytes.Buffer
	code := run([]string{"-backend", "api", "-model", "claude-haiku-5-5", "-out", out, in}, &log, &log)
	f, err := os.Open(out)
	if err != nil {
		return code, log.String(), nil
	}
	defer f.Close()
	var recs []map[string]any
	sc := bufio.NewScanner(f)
	for sc.Scan() {
		var m map[string]any
		if json.Unmarshal(sc.Bytes(), &m) == nil {
			recs = append(recs, m)
		}
	}
	return code, log.String(), recs
}

func TestRun_ApiErrorIsInconclusive(t *testing.T) {
	fakeAnthropic(t, func(w http.ResponseWriter, _ *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		w.WriteHeader(http.StatusUnauthorized)
		_, _ = w.Write([]byte(`{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key"}}`))
	})

	code, log, recs := judgeOnce(t)
	if code != 2 {
		t.Fatalf("exit %d, want 2 (INCONCLUSIVE) when the judge call fails:\n%s", code, log)
	}
	if !strings.Contains(log, "1 judge error(s)") {
		t.Errorf("the log must count the judge errors:\n%s", log)
	}
	if len(recs) != 1 || recs[0]["err"] == nil || recs[0]["verdict"] != nil {
		t.Fatalf("records = %v, want one error record without a verdict", recs)
	}
	for _, k := range []string{"at", "inputSha256", "toolRevision"} {
		if _, ok := recs[0][k].(string); !ok {
			t.Errorf("record lacks provenance field %q: %v", k, recs[0])
		}
	}
}

func TestRun_UnknownVerdictIsInconclusive(t *testing.T) {
	fakeAnthropic(t, streamText(`{"correctness":2,"helpfulness":2,"context":2,"routing":"ok","trace_issues":[],"verdict":"mostly fine","reason":"ok"}`))

	code, log, recs := judgeOnce(t)
	if code != 2 {
		t.Fatalf("exit %d, want 2 (INCONCLUSIVE): %q is not a verdict:\n%s", code, "mostly fine", log)
	}
	if len(recs) != 1 || recs[0]["verdict"] != nil || recs[0]["err"] == nil {
		t.Fatalf("records = %v, want an error record, not a verdict", recs)
	}
}

func TestRun_ValidVerdictIsPass(t *testing.T) {
	fakeAnthropic(t, streamText(`{"correctness":2,"helpfulness":2,"context":2,"routing":"ok","trace_issues":[],"verdict":"Pass","reason":"ok"}`))

	code, log, recs := judgeOnce(t)
	if code != 0 {
		t.Fatalf("exit %d, want 0:\n%s", code, log)
	}
	v, _ := recs[0]["verdict"].(map[string]any)
	if v["verdict"] != "pass" {
		t.Errorf("verdict = %v, want it normalized to pass", v["verdict"])
	}
}

func TestParseVerdict_IsCaseInsensitiveAndRejectsUnknown(t *testing.T) {
	for in, want := range map[string]string{`{"verdict":"FAIL"}`: "fail", `{"verdict":" Pass "}`: "pass"} {
		v, err := parseVerdict(in)
		if err != nil || v.Verdict != want {
			t.Errorf("parseVerdict(%s) = %+v, %v; want %s", in, v, err, want)
		}
	}
	for _, in := range []string{`{"verdict":"failed"}`, `{"verdict":""}`, `{"reason":"no verdict"}`} {
		if v, err := parseVerdict(in); err == nil {
			t.Errorf("parseVerdict(%s) = %+v, want an error", in, v)
		}
	}
}

func TestRun_NoCaseIsInconclusive(t *testing.T) {
	fakeAnthropic(t, streamText(`{"verdict":"pass"}`))
	dir := t.TempDir()
	in := filepath.Join(dir, "empty.json")
	if err := os.WriteFile(in, []byte("null"), 0o644); err != nil {
		t.Fatal(err)
	}
	var log bytes.Buffer
	if code := run([]string{"-backend", "api", "-model", "claude-haiku-5-5", "-out", filepath.Join(dir, "j.jsonl"), in}, &log, &log); code != 2 {
		t.Fatalf("exit %d, want 2 (INCONCLUSIVE): nothing to judge:\n%s", code, log.String())
	}
}
