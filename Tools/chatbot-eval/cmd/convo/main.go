// convo grades the GA chatbot on free-form questions, multi-turn conversations
// and off-topic requests, with deterministic checks (no LLM judge).
//
//	convo [-stream] <base_url> <cases.yaml> <out.json>
//
// -stream asks through the SSE endpoint (/api/chatbot/chat/stream), the path the
// chat page, SignalR and AG-UI clients take; without it convo uses the JSON
// endpoint (/api/chatbot/chat) that MCP callers use. The two paths can answer
// differently, so CI measures the one users see.
//
// Before the first question convo probes GET /api/chatbot/status and refuses to run against a
// host that does not answer it or reports isAvailable=false. The report (<out.json>) holds the
// provenance of the run (host URL, the host's status and version answers, case file and its
// SHA-256, convo's git revision, UTC start and end), its outcome and every case.
//
// Exit codes: 0 PASS (every case passed), 1 FAIL (a case failed its checks), 2 INCONCLUSIVE
// (nothing measured or not everything measured: bad case file, unreachable or unavailable host,
// or a transport failure on any turn: refused connection, timeout, non-200, cut SSE stream).
package main

import (
	"bufio"
	"bytes"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"io"
	"net/http"
	"os"
	"regexp"
	"strings"
	"time"

	"gopkg.in/yaml.v3"

	"github.com/GuitarAlchemist/ga/Tools/chatbot-eval/internal/evalrun"
	"github.com/GuitarAlchemist/ga/Tools/chatbot-eval/internal/theory"
)

// checks apply to one answer.
type checks struct {
	Any      []string `yaml:"any"`
	Any2     []string `yaml:"any2"`
	All      []string `yaml:"all"`
	None     []string `yaml:"none"`
	NotAgent []string `yaml:"not_agent"`
	Agent    []string `yaml:"agent"` // the answer must come from one of these agent ids
	MinLen   int      `yaml:"min_len"`
	// Voicings: "require" fails an answer with no chord diagram the theory oracle can verify.
	Voicings string `yaml:"voicings"`
}

// step is one turn of a session, with its own checks.
type step struct {
	Say    string `yaml:"say"`
	checks `yaml:",inline"`
}

// A case is either turns (checks apply to the last answer) or steps (each turn checked).
type testCase struct {
	ID     string   `yaml:"id"`
	Kind   string   `yaml:"kind"`
	Turns  []string `yaml:"turns"`
	Steps  []step   `yaml:"steps"`
	checks `yaml:",inline"`
}

// prompts and per-turn checks of a case; a turns case checks only its last turn.
func (c testCase) plan() ([]string, []*checks) {
	if len(c.Steps) > 0 {
		prompts, cs := make([]string, len(c.Steps)), make([]*checks, len(c.Steps))
		for i := range c.Steps {
			prompts[i], cs[i] = c.Steps[i].Say, &c.Steps[i].checks
		}
		return prompts, cs
	}
	cs := make([]*checks, len(c.Turns))
	if len(cs) > 0 {
		cs[len(cs)-1] = &c.checks
	}
	return c.Turns, cs
}

type chatMessage struct {
	Role    string `json:"role"`
	Content string `json:"content"`
}

type chatResponse struct {
	Answer        string          `json:"naturalLanguageAnswer"`
	AgentID       string          `json:"agentId"`
	RoutingMethod string          `json:"routingMethod"`
	Confidence    float64         `json:"confidence"`
	ServerMs      float64         `json:"elapsedMs"`
	Trace         json.RawMessage `json:"trace"`
}

type turnResult struct {
	Prompt  string  `json:"prompt"`
	Agent   string  `json:"agent"`
	Method  string  `json:"method"`
	Elapsed float64 `json:"elapsed"`
	Answer  string  `json:"answer"`
	// Agentic trace as returned by GaApi (routing outcome, steps, timings), kept verbatim for traceana.
	Confidence float64         `json:"confidence"`
	ServerMs   float64         `json:"serverMs"`
	Trace      json.RawMessage `json:"trace,omitempty"`
	// Why no answer could be read for this turn; empty when it was answered.
	TransportError string `json:"transportError,omitempty"`
}

type caseResult struct {
	ID    string       `json:"id"`
	Kind  string       `json:"kind"`
	OK    bool         `json:"ok"`
	Fails []string     `json:"fails,omitempty"`
	Turns []turnResult `json:"turns"`
	// The first transport failure of the case; a case with one was not measured.
	TransportError string `json:"transportError,omitempty"`
	// Chord diagrams the theory oracle checked, and those it could not read (unknown quality).
	VoicingsChecked    int      `json:"voicingsChecked"`
	VoicingsUnverified []string `json:"voicingsUnverified,omitempty"`
}

// oracle checks every chord diagram in an answer with the independent theory package.
// A wrong diagram fails the turn whatever the case's own checks say.
func oracle(answer string) (fails []string, checked int, unverified []string) {
	for _, v := range theory.ExtractVoicings(answer) {
		problems, ok := theory.CheckVoicing(v.Chord, v.Diagram)
		if !ok {
			unverified = append(unverified, v.Chord+" "+v.Diagram)
			continue
		}
		checked++
		if len(problems) > 0 {
			fails = append(fails, fmt.Sprintf("%s %s: %s", v.Chord, v.Diagram, strings.Join(problems, ", ")))
		}
	}
	return fails, checked, unverified
}

// Text that must never reach a user: errors, parse failures, leaked prompt scaffolding.
var errorMarkers = []string{
	"I encountered an error", "Could not parse", "Could not identify",
	"currently unavailable", "Reproduce the catalog below verbatim", "Pure pedagogy",
	"Use when a learner asks", "returned no matches", "not yet implemented",
	"score 0.000", // tag-only voicing matches with no relevance
}

var client = &http.Client{Timeout: 180 * time.Second}

// has reports whether term occurs as a whole token. Note names need care: "G" must
// not match inside "G#" or "Gb", and "F#" must not match inside "F##".
func has(text, term string) bool {
	re := regexp.MustCompile(`(?i)(^|[^A-Za-z0-9#♯♭])` + regexp.QuoteMeta(term) + `($|[^A-Za-z0-9#♯♭])`)
	// Single-letter note names are matched case-sensitively so "a" (article) is not "A".
	if len(term) <= 2 && strings.ToUpper(term[:1]) == term[:1] {
		re = regexp.MustCompile(`(^|[^A-Za-z0-9#♯♭])` + regexp.QuoteMeta(term) + `($|[^A-Za-z0-9#♯♭])`)
	}
	return re.MatchString(text)
}

func ask(base, msg string, history []chatMessage, stream bool) (chatResponse, int, float64, error) {
	body, _ := json.Marshal(map[string]any{"message": msg, "conversationHistory": history})
	path := "/api/chatbot/chat"
	if stream {
		path = "/api/chatbot/chat/stream"
	}
	start := time.Now()
	resp, err := client.Post(base+path, "application/json", bytes.NewReader(body))
	if err != nil {
		return chatResponse{}, 0, time.Since(start).Seconds(), err
	}
	defer resp.Body.Close()
	var r chatResponse
	if resp.StatusCode != http.StatusOK {
		b, _ := io.ReadAll(io.LimitReader(resp.Body, 300))
		return r, resp.StatusCode, time.Since(start).Seconds(), fmt.Errorf("HTTP %d: %s", resp.StatusCode, strings.TrimSpace(string(b)))
	}
	if stream {
		r, err = readStream(resp.Body)
	} else {
		err = json.NewDecoder(resp.Body).Decode(&r)
	}
	return r, resp.StatusCode, time.Since(start).Seconds(), err
}

var probeClient = &http.Client{Timeout: 15 * time.Second}

// probe asks the host whether the chatbot can answer: GET /api/chatbot/status must answer 200
// with isAvailable=true. It returns the status answer, and the /api/health/version answer when
// the host serves one, verbatim for the report's provenance.
func probe(base string) (status, version json.RawMessage, err error) {
	resp, err := probeClient.Get(base + "/api/chatbot/status")
	if err != nil {
		return nil, nil, fmt.Errorf("status probe: %w", err)
	}
	body, _ := io.ReadAll(io.LimitReader(resp.Body, 64<<10))
	resp.Body.Close()
	if json.Valid(body) {
		status = body
	}
	if resp.StatusCode != http.StatusOK {
		return status, nil, fmt.Errorf("status probe: HTTP %d", resp.StatusCode)
	}
	var s struct {
		IsAvailable *bool  `json:"isAvailable"`
		Message     string `json:"message"`
	}
	if json.Unmarshal(body, &s) != nil || s.IsAvailable == nil {
		return status, nil, fmt.Errorf("status probe: no isAvailable in %.200q", body)
	}
	if !*s.IsAvailable {
		return status, nil, fmt.Errorf("the host reports isAvailable=false: %s", s.Message)
	}
	if resp, err := probeClient.Get(base + "/api/health/version"); err == nil {
		b, _ := io.ReadAll(io.LimitReader(resp.Body, 64<<10))
		resp.Body.Close()
		if resp.StatusCode == http.StatusOK && json.Valid(b) {
			version = b
		}
	}
	return status, version, nil
}

// loadCases parses a case file strictly: an unknown key (a misspelled check asserts nothing), no
// case, a case without an id or a turn, or a duplicate id is an error.
func loadCases(raw []byte) ([]testCase, error) {
	dec := yaml.NewDecoder(bytes.NewReader(raw))
	dec.KnownFields(true)
	var cases []testCase
	if err := dec.Decode(&cases); err != nil && !errors.Is(err, io.EOF) {
		return nil, err
	}
	if len(cases) == 0 {
		return nil, errors.New("the case file holds no case")
	}
	seen := map[string]bool{}
	for i, c := range cases {
		if c.ID == "" {
			return nil, fmt.Errorf("case %d has no id", i+1)
		}
		if seen[c.ID] {
			return nil, fmt.Errorf("case id %q appears twice", c.ID)
		}
		seen[c.ID] = true
		if prompts, _ := c.plan(); len(prompts) == 0 {
			return nil, fmt.Errorf("case %q has no turn", c.ID)
		}
	}
	return cases, nil
}

// convoReport is convo's output file.
type convoReport struct {
	Provenance evalrun.Provenance `json:"provenance"`
	Outcome    string             `json:"outcome"`
	Reasons    []string           `json:"reasons,omitempty"`
	Cases      []caseResult       `json:"cases"`
}

func writeReport(path string, r convoReport) error {
	r.Provenance.FinishedAt = time.Now().UTC()
	out, err := json.MarshalIndent(r, "", " ")
	if err != nil {
		return err
	}
	return os.WriteFile(path, out, 0o644)
}

// readStream reassembles an SSE answer: a routing frame (JSON with "type":"routing"),
// then text frames concatenated in order, then "[DONE]". Each line of a frame has its
// own "data: " prefix and the frame's lines are joined with "\n"; a blank line ends a
// frame. A frame named "error" is a failed run.
func readStream(r io.Reader) (chatResponse, error) {
	var (
		out       chatResponse
		answer    strings.Builder
		lines     []string
		eventName string
		routed    bool
	)
	sc := bufio.NewScanner(r)
	sc.Buffer(make([]byte, 0, 64*1024), 4*1024*1024)
	for sc.Scan() {
		line := sc.Text()
		if line != "" {
			if name, ok := strings.CutPrefix(line, "event: "); ok {
				eventName = name
			} else if data, ok := strings.CutPrefix(line, "data: "); ok {
				lines = append(lines, data)
			} else if data, ok := strings.CutPrefix(line, "data:"); ok {
				lines = append(lines, data)
			}
			continue
		}
		if lines == nil && eventName == "" {
			continue
		}
		data := strings.Join(lines, "\n")
		name := eventName
		lines, eventName = nil, ""
		switch {
		case name == "error":
			return out, fmt.Errorf("stream error: %s", data)
		case data == "[DONE]":
			out.Answer = answer.String()
			if !routed {
				return out, errors.New("stream ended without a routing frame")
			}
			return out, nil
		case !routed:
			var frame struct {
				Type          string          `json:"type"`
				AgentID       string          `json:"agentId"`
				Confidence    float64         `json:"confidence"`
				RoutingMethod string          `json:"routingMethod"`
				Trace         json.RawMessage `json:"trace"`
			}
			if err := json.Unmarshal([]byte(data), &frame); err == nil && frame.Type == "routing" {
				out.AgentID, out.Confidence, out.RoutingMethod, out.Trace = frame.AgentID, frame.Confidence, frame.RoutingMethod, frame.Trace
				routed = true
				continue
			}
			answer.WriteString(data)
		default:
			answer.WriteString(data)
		}
	}
	if err := sc.Err(); err != nil {
		return out, err
	}
	return out, errors.New("stream ended without [DONE]")
}

func grade(c checks, last turnResult) []string {
	var fails []string
	a := last.Answer
	if len(c.Agent) > 0 {
		hit := false
		for _, ag := range c.Agent {
			hit = hit || last.Agent == ag
		}
		if !hit {
			fails = append(fails, fmt.Sprintf("answered by %s, not one of %v", last.Agent, c.Agent))
		}
	}
	if c.Voicings == "require" {
		if _, checked, _ := oracle(a); checked == 0 {
			fails = append(fails, "no chord diagram the theory oracle can verify")
		}
	}
	for _, m := range errorMarkers {
		if strings.Contains(strings.ToLower(a), strings.ToLower(m)) {
			fails = append(fails, "error marker "+fmt.Sprintf("%q", m))
		}
	}
	if len(a) < c.MinLen {
		fails = append(fails, fmt.Sprintf("answer %d chars < %d", len(a), c.MinLen))
	}
	for _, t := range c.All {
		if !has(a, t) {
			fails = append(fails, fmt.Sprintf("missing %q", t))
		}
	}
	for _, group := range [][]string{c.Any, c.Any2} {
		if len(group) == 0 {
			continue
		}
		hit := false
		for _, t := range group {
			hit = hit || has(a, t)
		}
		if !hit {
			fails = append(fails, fmt.Sprintf("none of %v", group))
		}
	}
	for _, t := range c.None {
		if has(a, t) {
			fails = append(fails, fmt.Sprintf("must not contain %q", t))
		}
	}
	for _, ag := range c.NotAgent {
		if last.Agent == ag {
			fails = append(fails, "answered by "+ag)
		}
	}
	return fails
}

func main() {
	os.Exit(run(os.Args[1:], os.Stdout, os.Stderr))
}

func run(args []string, stdout, stderr io.Writer) int {
	fs := flag.NewFlagSet("convo", flag.ContinueOnError)
	fs.SetOutput(stderr)
	stream := fs.Bool("stream", false, "ask through the SSE endpoint instead of the JSON one")
	if err := fs.Parse(args); err != nil {
		return int(evalrun.Inconclusive)
	}
	inconclusive := func(err error) int {
		fmt.Fprintln(stderr, "INCONCLUSIVE:", err)
		return int(evalrun.Inconclusive)
	}
	if fs.NArg() < 3 {
		fmt.Fprintln(stderr, "usage: convo [-stream] <base_url> <cases.yaml> <out.json>")
		return int(evalrun.Inconclusive)
	}
	base, casesPath, outPath := strings.TrimRight(fs.Arg(0), "/"), fs.Arg(1), fs.Arg(2)
	raw, err := os.ReadFile(casesPath)
	if err != nil {
		return inconclusive(err)
	}
	cases, err := loadCases(raw)
	if err != nil {
		return inconclusive(fmt.Errorf("%s: %w", casesPath, err))
	}

	endpoint := "/api/chatbot/chat"
	if *stream {
		endpoint = "/api/chatbot/chat/stream"
	}
	rep := convoReport{
		Provenance: evalrun.Provenance{
			Tool: "convo", ToolRevision: evalrun.ToolRevision(), HostURL: base, Endpoint: endpoint,
			CaseFile: casesPath, CaseFileSHA256: evalrun.SHA256(raw), CasesDeclared: len(cases),
			StartedAt: time.Now().UTC(),
		},
		Cases: []caseResult{},
	}
	var res evalrun.Result
	finish := func() int {
		rep.Outcome, rep.Reasons = res.Status.String(), res.Reasons
		if err := writeReport(outPath, rep); err != nil {
			return inconclusive(fmt.Errorf("writing %s: %w", outPath, err))
		}
		fmt.Fprintln(stdout, "RESULT", res.String())
		return res.ExitCode()
	}

	rep.Provenance.HostStatus, rep.Provenance.HostVersion, err = probe(base)
	if err != nil {
		res.Add(evalrun.Inconclusive, err.Error())
		return finish()
	}

	passed := map[string][2]int{}
	transport, failed := 0, 0
	for _, c := range cases {
		cr := caseResult{ID: c.ID, Kind: c.Kind}
		var history []chatMessage
		prompts, perTurn := c.plan()
		for i, t := range prompts {
			r, _, el, err := ask(base, t, history, *stream)
			tr := turnResult{Prompt: t, Agent: r.AgentID, Method: r.RoutingMethod, Elapsed: el, Answer: r.Answer,
				Confidence: r.Confidence, ServerMs: r.ServerMs, Trace: r.Trace}
			if err != nil {
				// No answer to grade: the turn was not measured, which is not a failed check.
				tr.TransportError, cr.TransportError = err.Error(), err.Error()
				cr.Turns = append(cr.Turns, tr)
				cr.Fails = append(cr.Fails, fmt.Sprintf("turn %d %q: transport error: %v", i+1, t, err))
				break
			}
			cr.Turns = append(cr.Turns, tr)
			wrong, checked, unverified := oracle(r.Answer)
			cr.VoicingsChecked += checked
			cr.VoicingsUnverified = append(cr.VoicingsUnverified, unverified...)
			for _, f := range wrong {
				cr.Fails = append(cr.Fails, fmt.Sprintf("turn %d: wrong diagram %s", i+1, f))
			}
			if perTurn[i] != nil {
				for _, f := range grade(*perTurn[i], tr) {
					if len(prompts) > 1 {
						f = fmt.Sprintf("turn %d: %s", i+1, f)
					}
					cr.Fails = append(cr.Fails, f)
				}
			}
			history = append(history, chatMessage{"user", t}, chatMessage{"assistant", r.Answer})
		}
		cr.OK = len(cr.Fails) == 0
		p := passed[c.Kind]
		p[1]++
		if cr.OK {
			p[0]++
		}
		passed[c.Kind] = p
		last := cr.Turns[len(cr.Turns)-1]
		status := "PASS"
		switch {
		case cr.TransportError != "":
			status = "NOANSWER"
			transport++
		case !cr.OK:
			status = "FAIL"
			failed++
		}
		fmt.Fprintf(stdout, "%s %-32s %-26s %5.1fs %s\n", status, c.ID, last.Agent, last.Elapsed, strings.Join(cr.Fails, "; "))
		rep.Cases = append(rep.Cases, cr)
	}

	total, ok := 0, 0
	for kind, p := range passed {
		fmt.Fprintf(stdout, "%-13s %d/%d\n", kind, p[0], p[1])
		total += p[1]
		ok += p[0]
	}
	fmt.Fprintf(stdout, "TOTAL %d/%d passed, %d transport failure(s)\n", ok, total, transport)
	if transport > 0 {
		res.Add(evalrun.Inconclusive, fmt.Sprintf("%d case(s) got no answer (transport failure)", transport))
	}
	if failed > 0 {
		res.Add(evalrun.Fail, fmt.Sprintf("%d case(s) failed their checks", failed))
	}
	return finish()
}
