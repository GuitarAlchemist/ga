package main

import (
	"bytes"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

const readyStatus = `{"isAvailable":true,"message":"Chatbot is ready","generationOk":null,"timestamp":"2026-12-01T00:00:00Z"}`

const oneCase = "- id: triad\n  kind: free\n  turns: [\"Notes of C major?\"]\n  all: [C, E, G]\n"

// fakeHost is a GaApi stand-in: /api/chatbot/status answers status, the chat endpoints answer chat.
type fakeHost struct {
	*httptest.Server
	chats atomic.Int32
}

func newHost(t *testing.T, status string, chat http.HandlerFunc) *fakeHost {
	t.Helper()
	h := &fakeHost{}
	mux := http.NewServeMux()
	mux.HandleFunc("GET /api/chatbot/status", func(w http.ResponseWriter, _ *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(status))
	})
	count := func(w http.ResponseWriter, r *http.Request) {
		h.chats.Add(1)
		chat(w, r)
	}
	mux.HandleFunc("POST /api/chatbot/chat", count)
	mux.HandleFunc("POST /api/chatbot/chat/stream", count)
	h.Server = httptest.NewServer(mux)
	t.Cleanup(h.Close)
	return h
}

func answer(text string) http.HandlerFunc {
	return func(w http.ResponseWriter, _ *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		_ = json.NewEncoder(w).Encode(map[string]any{"naturalLanguageAnswer": text, "agentId": "agent.theory", "routingMethod": "semantic"})
	}
}

func writeCases(t *testing.T, src string) string {
	t.Helper()
	p := filepath.Join(t.TempDir(), "cases.yaml")
	if err := os.WriteFile(p, []byte(src), 0o644); err != nil {
		t.Fatal(err)
	}
	return p
}

// report is what the tests read back from convo's output, whatever its shape.
type report struct {
	Provenance map[string]any `json:"provenance"`
	Outcome    string         `json:"outcome"`
	Cases      []struct {
		ID             string `json:"id"`
		OK             bool   `json:"ok"`
		TransportError string `json:"transportError"`
		Turns          []struct {
			TransportError string `json:"transportError"`
		} `json:"turns"`
	} `json:"cases"`
}

func readReport(t *testing.T, path string) report {
	t.Helper()
	raw, err := os.ReadFile(path)
	if err != nil {
		t.Fatalf("convo wrote no report: %v", err)
	}
	var r report
	if trimmed := bytes.TrimSpace(raw); len(trimmed) > 0 && trimmed[0] == '[' {
		err = json.Unmarshal(raw, &r.Cases) // the shape before provenance
	} else {
		err = json.Unmarshal(raw, &r)
	}
	if err != nil {
		t.Fatalf("unreadable report: %v\n%s", err, raw)
	}
	return r
}

func runConvo(t *testing.T, args ...string) (int, string) {
	t.Helper()
	var out bytes.Buffer
	code := run(args, &out, &out)
	return code, out.String()
}

func TestRun_RefusedHostIsInconclusive(t *testing.T) {
	srv := httptest.NewServer(http.NotFoundHandler())
	url := srv.URL
	srv.Close()
	out := filepath.Join(t.TempDir(), "out.json")

	code, log := runConvo(t, url, writeCases(t, oneCase), out)
	if code != 2 {
		t.Fatalf("exit %d, want 2 (INCONCLUSIVE) for an unreachable host:\n%s", code, log)
	}
	if !strings.Contains(log, "INCONCLUSIVE") {
		t.Errorf("log should say INCONCLUSIVE:\n%s", log)
	}
}

func TestRun_Http500IsInconclusive(t *testing.T) {
	h := newHost(t, readyStatus, func(w http.ResponseWriter, _ *http.Request) {
		http.Error(w, "boom", http.StatusInternalServerError)
	})
	out := filepath.Join(t.TempDir(), "out.json")

	code, log := runConvo(t, h.URL, writeCases(t, oneCase), out)
	if code != 2 {
		t.Fatalf("exit %d, want 2 (INCONCLUSIVE) for HTTP 500:\n%s", code, log)
	}
	r := readReport(t, out)
	if len(r.Cases) != 1 || r.Cases[0].TransportError == "" || r.Cases[0].Turns[0].TransportError == "" {
		t.Fatalf("the case and its turn must record the transport error: %+v", r.Cases)
	}
	if r.Outcome != "INCONCLUSIVE" {
		t.Errorf("report outcome = %q, want INCONCLUSIVE", r.Outcome)
	}
}

func TestRun_CutStreamIsInconclusive(t *testing.T) {
	h := newHost(t, readyStatus, func(w http.ResponseWriter, _ *http.Request) {
		w.Header().Set("Content-Type", "text/event-stream")
		_, _ = w.Write([]byte("data: {\"type\":\"routing\",\"agentId\":\"agent.theory\"}\n\ndata: C E G\n\n"))
	})
	out := filepath.Join(t.TempDir(), "out.json")

	code, log := runConvo(t, "-stream", h.URL, writeCases(t, oneCase), out)
	if code != 2 {
		t.Fatalf("exit %d, want 2 (INCONCLUSIVE) for a stream cut before [DONE]:\n%s", code, log)
	}
	if r := readReport(t, out); len(r.Cases) != 1 || r.Cases[0].TransportError == "" {
		t.Fatalf("the case must record the transport error: %+v", r.Cases)
	}
}

func TestRun_UnavailableHostIsInconclusiveAndNotAsked(t *testing.T) {
	h := newHost(t, `{"isAvailable":false,"message":"Chatbot is not available"}`, answer("C E G"))
	out := filepath.Join(t.TempDir(), "out.json")

	code, log := runConvo(t, h.URL, writeCases(t, oneCase), out)
	if code != 2 {
		t.Fatalf("exit %d, want 2 (INCONCLUSIVE) when /api/chatbot/status says isAvailable=false:\n%s", code, log)
	}
	if n := h.chats.Load(); n != 0 {
		t.Errorf("convo asked %d question(s) of a host that is not available", n)
	}
}

func TestRun_ZeroCasesIsInconclusive(t *testing.T) {
	h := newHost(t, readyStatus, answer("C E G"))
	for name, src := range map[string]string{"empty list": "[]\n", "empty file": ""} {
		t.Run(name, func(t *testing.T) {
			code, log := runConvo(t, h.URL, writeCases(t, src), filepath.Join(t.TempDir(), "out.json"))
			if code != 2 {
				t.Fatalf("exit %d, want 2 (INCONCLUSIVE) for a case file with no case:\n%s", code, log)
			}
			if strings.Contains(log, "TOTAL 0/0 passed") {
				t.Errorf("zero cases must not print a pass:\n%s", log)
			}
		})
	}
}

func TestRun_DuplicateCaseIdIsInconclusive(t *testing.T) {
	h := newHost(t, readyStatus, answer("C E G"))
	code, log := runConvo(t, h.URL, writeCases(t, oneCase+oneCase), filepath.Join(t.TempDir(), "out.json"))
	if code != 2 {
		t.Fatalf("exit %d, want 2 (INCONCLUSIVE) for a duplicate case id:\n%s", code, log)
	}
	if h.chats.Load() != 0 {
		t.Error("a bad case file must be refused before any question")
	}
}

func TestRun_UnknownFieldIsInconclusive(t *testing.T) {
	h := newHost(t, readyStatus, answer("nothing useful"))
	src := "- id: typo\n  kind: free\n  turns: [\"Notes of C major?\"]\n  alll: [C, E, G]\n"
	code, log := runConvo(t, h.URL, writeCases(t, src), filepath.Join(t.TempDir(), "out.json"))
	if code != 2 {
		t.Fatalf("exit %d, want 2 (INCONCLUSIVE): a misspelled key would assert nothing:\n%s", code, log)
	}
}

func TestRun_FailedCheckIsFailNotInconclusive(t *testing.T) {
	h := newHost(t, readyStatus, answer("I do not know."))
	out := filepath.Join(t.TempDir(), "out.json")

	code, log := runConvo(t, h.URL, writeCases(t, oneCase), out)
	if code != 1 {
		t.Fatalf("exit %d, want 1 (FAIL) for an answer that misses the notes:\n%s", code, log)
	}
	if r := readReport(t, out); r.Cases[0].TransportError != "" {
		t.Errorf("a failed check is not a transport error: %q", r.Cases[0].TransportError)
	}
}

func TestRun_ReportRecordsProvenance(t *testing.T) {
	h := newHost(t, readyStatus, answer("C, E and G"))
	cases := writeCases(t, oneCase)
	out := filepath.Join(t.TempDir(), "out.json")
	before := time.Now().UTC().Add(-time.Second)

	if code, log := runConvo(t, h.URL, cases, out); code != 0 {
		t.Fatalf("exit %d, want 0:\n%s", code, log)
	}
	r := readReport(t, out)
	p := r.Provenance
	if p == nil {
		t.Fatal("the report has no provenance")
	}
	raw, _ := os.ReadFile(cases)
	sum := sha256.Sum256(raw)
	if p["hostUrl"] != h.URL {
		t.Errorf("hostUrl = %v, want %s", p["hostUrl"], h.URL)
	}
	if p["caseFileSha256"] != hex.EncodeToString(sum[:]) {
		t.Errorf("caseFileSha256 = %v", p["caseFileSha256"])
	}
	if p["casesDeclared"] != float64(1) {
		t.Errorf("casesDeclared = %v, want 1", p["casesDeclared"])
	}
	if st, _ := p["hostStatus"].(map[string]any); st["isAvailable"] != true {
		t.Errorf("hostStatus = %v, want the verbatim status answer", p["hostStatus"])
	}
	if _, ok := p["toolRevision"].(string); !ok {
		t.Errorf("toolRevision missing: %v", p)
	}
	for _, k := range []string{"startedAt", "finishedAt"} {
		s, _ := p[k].(string)
		ts, err := time.Parse(time.RFC3339Nano, s)
		if err != nil || ts.Before(before) || !strings.HasSuffix(s, "Z") {
			t.Errorf("%s = %q, want a UTC timestamp of this run", k, s)
		}
	}
	if r.Outcome != "PASS" {
		t.Errorf("outcome = %q, want PASS", r.Outcome)
	}
}

// The strict parser must accept every case file the repository ships.
func TestLoadCases_RepositoryCaseFilesAreStrict(t *testing.T) {
	files, _ := filepath.Glob(filepath.Join("..", "..", "cases", "*.yaml"))
	if len(files) == 0 {
		t.Fatal("no case file found")
	}
	for _, f := range files {
		raw, err := os.ReadFile(f)
		if err != nil {
			t.Fatal(err)
		}
		if _, err := loadCases(raw); err != nil {
			t.Errorf("%s: %v", f, err)
		}
	}
}

func TestLoadCases_CaseWithoutTurnIsAnError(t *testing.T) {
	if _, err := loadCases([]byte("- id: empty\n  kind: free\n  all: [C]\n")); err == nil {
		t.Fatal("a case with no turn measures nothing")
	}
}
