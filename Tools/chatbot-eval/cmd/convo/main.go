// convo grades the GA chatbot on free-form questions, multi-turn conversations
// and off-topic requests, with deterministic checks (no LLM judge).
//
//	convo [-stream] <base_url> <cases.yaml> <out.json>
//
// -stream asks through the SSE endpoint (/api/chatbot/chat/stream), the path the
// chat page, SignalR and AG-UI clients take; without it convo uses the JSON
// endpoint (/api/chatbot/chat) that MCP callers use. The two paths can answer
// differently, so CI measures the one users see.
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
}

type caseResult struct {
	ID    string       `json:"id"`
	Kind  string       `json:"kind"`
	OK    bool         `json:"ok"`
	Fails []string     `json:"fails,omitempty"`
	Turns []turnResult `json:"turns"`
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
	if resp.StatusCode == http.StatusOK {
		if stream {
			r, err = readStream(resp.Body)
		} else {
			err = json.NewDecoder(resp.Body).Decode(&r)
		}
	}
	return r, resp.StatusCode, time.Since(start).Seconds(), err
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
	stream := flag.Bool("stream", false, "ask through the SSE endpoint instead of the JSON one")
	flag.Parse()
	if flag.NArg() < 3 {
		fmt.Fprintln(os.Stderr, "usage: convo [-stream] <base_url> <cases.yaml> <out.json>")
		os.Exit(2)
	}
	base, casesPath, outPath := flag.Arg(0), flag.Arg(1), flag.Arg(2)
	raw, err := os.ReadFile(casesPath)
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(2)
	}
	var cases []testCase
	if err := yaml.Unmarshal(raw, &cases); err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(2)
	}

	var results []caseResult
	passed := map[string][2]int{}
	for _, c := range cases {
		cr := caseResult{ID: c.ID, Kind: c.Kind}
		var history []chatMessage
		prompts, perTurn := c.plan()
		for i, t := range prompts {
			r, code, el, err := ask(base, t, history, *stream)
			tr := turnResult{Prompt: t, Agent: r.AgentID, Method: r.RoutingMethod, Elapsed: el, Answer: r.Answer,
				Confidence: r.Confidence, ServerMs: r.ServerMs, Trace: r.Trace}
			cr.Turns = append(cr.Turns, tr)
			if err != nil || code != http.StatusOK {
				cr.Fails = append(cr.Fails, fmt.Sprintf("turn %d %q: HTTP %d %v", i+1, t, code, err))
				break
			}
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
		if !cr.OK {
			status = "FAIL"
		}
		fmt.Printf("%s %-32s %-26s %5.1fs %s\n", status, c.ID, last.Agent, last.Elapsed, strings.Join(cr.Fails, "; "))
		results = append(results, cr)
	}

	out, _ := json.MarshalIndent(results, "", " ")
	_ = os.WriteFile(outPath, out, 0o644)
	total, ok := 0, 0
	for kind, p := range passed {
		fmt.Printf("%-13s %d/%d\n", kind, p[0], p[1])
		total += p[1]
		ok += p[0]
	}
	fmt.Printf("TOTAL %d/%d passed\n", ok, total)
	if ok < total {
		os.Exit(1)
	}
}
