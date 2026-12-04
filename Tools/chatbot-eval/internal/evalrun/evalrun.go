// Package evalrun reads the outputs of one chatbot evaluation run: the JSON written by convo
// and, optionally, the JSONL written by judge. evalgate and abrun share it so they agree on
// what a good case is, and every tool shares its Status so they agree on what PASS means.
package evalrun

import (
	"bufio"
	"bytes"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"os"
	"regexp"
	"runtime/debug"
	"sort"
	"strings"
	"time"

	"gopkg.in/yaml.v3"
)

// Status is the outcome of one tool run. Its value is the tool's exit code.
type Status int

const (
	// Pass: everything was measured and nothing regressed or failed.
	Pass Status = iota
	// Fail: a real check or musical regression was measured.
	Fail
	// Inconclusive: the run could not measure (bad input, unreachable host, transport or judge
	// failure, broken baseline). It is never a pass.
	Inconclusive
)

func (s Status) String() string {
	return [...]string{"PASS", "FAIL", "INCONCLUSIVE"}[s]
}

// Result is a Status with the reasons that led to it.
type Result struct {
	Status  Status
	Reasons []string
}

// Add raises the status to s when s is worse (Inconclusive > Fail > Pass) and records reason.
func (r *Result) Add(s Status, reason string) {
	if s > r.Status {
		r.Status = s
	}
	if reason != "" {
		r.Reasons = append(r.Reasons, reason)
	}
}

// ExitCode is the process exit code of the result: 0 PASS, 1 FAIL, 2 INCONCLUSIVE.
func (r Result) ExitCode() int { return int(r.Status) }

// String is the one-line form tools print last: "INCONCLUSIVE: reason; reason".
func (r Result) String() string {
	if len(r.Reasons) == 0 {
		return r.Status.String()
	}
	return r.Status.String() + ": " + strings.Join(r.Reasons, "; ")
}

// Provenance says what a convo report measured: which host, which case file, when, with which
// build of convo. GaApi's /api/chatbot/status reports neither a build SHA nor the chat model or
// embedder, so HostStatus and HostVersion keep what the host does report, verbatim.
type Provenance struct {
	Tool           string          `json:"tool,omitempty"`
	ToolRevision   string          `json:"toolRevision"`
	HostURL        string          `json:"hostUrl"`
	Endpoint       string          `json:"endpoint,omitempty"`
	HostStatus     json.RawMessage `json:"hostStatus,omitempty"`  // GET /api/chatbot/status
	HostVersion    json.RawMessage `json:"hostVersion,omitempty"` // GET /api/health/version, when served
	CaseFile       string          `json:"caseFile"`
	CaseFileSHA256 string          `json:"caseFileSha256"`
	CasesDeclared  int             `json:"casesDeclared"`
	StartedAt      time.Time       `json:"startedAt"`
	FinishedAt     time.Time       `json:"finishedAt"`
}

// ToolRevision is the git revision the running binary was built from (vcs.revision, with
// "+modified" for a dirty tree), or "unknown" when the build did not stamp it (go run, go test).
func ToolRevision() string {
	info, ok := debug.ReadBuildInfo()
	if !ok {
		return "unknown"
	}
	rev, modified := "", false
	for _, s := range info.Settings {
		switch s.Key {
		case "vcs.revision":
			rev = s.Value
		case "vcs.modified":
			modified = s.Value == "true"
		}
	}
	if rev == "" {
		return "unknown"
	}
	if modified {
		rev += "+modified"
	}
	return rev
}

// SHA256 is the hex SHA-256 of data.
func SHA256(data []byte) string {
	sum := sha256.Sum256(data)
	return hex.EncodeToString(sum[:])
}

// DecodeCases reads a convo report into the reader's own case type T. A report is an object
// {"provenance", "outcome", "cases"}; a report written before provenance is a bare array of cases.
func DecodeCases[T any](data []byte) ([]T, *Provenance, string, error) {
	data = bytes.TrimSpace(data)
	if len(data) > 0 && data[0] == '{' {
		var r struct {
			Provenance *Provenance `json:"provenance"`
			Outcome    string      `json:"outcome"`
			Cases      []T         `json:"cases"`
		}
		if err := json.Unmarshal(data, &r); err != nil {
			return nil, nil, "", err
		}
		return r.Cases, r.Provenance, r.Outcome, nil
	}
	var cases []T
	err := json.Unmarshal(data, &cases)
	return cases, nil, "", err
}

type convoCase struct {
	ID             string   `json:"id"`
	OK             bool     `json:"ok"`
	Fails          []string `json:"fails"`
	TransportError string   `json:"transportError"`
	Turns          []struct {
		Agent   string  `json:"agent"`
		Elapsed float64 `json:"elapsed"`
	} `json:"turns"`
	VoicingsChecked    int      `json:"voicingsChecked"`
	VoicingsUnverified []string `json:"voicingsUnverified"`
}

type judgeRecord struct {
	Case    string `json:"case"`
	Verdict *struct {
		Verdict string `json:"verdict"`
		Reason  string `json:"reason"`
	} `json:"verdict"`
	CostUSD float64 `json:"costUsd"`
}

// Outcome is one case of one run.
type Outcome struct {
	DetOK bool
	Fails []string // deterministic check failures reported by convo
	// Transport is why convo could not get an answer (refused, timeout, non-200, cut stream);
	// empty when every turn was answered. A transport failure is not a check failure.
	Transport string
	Judge     string // pass | fail | "" (not judged, or a judge error)
	JudgeErr  bool   // the judge ran but gave no valid verdict for this case
	Reason    string
	Seconds   float64  // slowest turn
	Agents    []string // answering agent of each turn, in order
	// Chord diagrams the theory oracle checked, and the number it could not read.
	VoicingsChecked    int
	VoicingsUnverified int
}

// Good reports whether the deterministic checks passed and the judge did not fail the case.
// A judge error is not a failure here; it makes the whole run inconclusive instead (Problems).
func (o Outcome) Good() bool { return o.DetOK && o.Judge != "fail" }

// Run is every case of one run, keyed by case id.
type Run struct {
	Cases map[string]Outcome
	Cost  float64
	// Judge errors: records without a valid verdict (API error, unreadable reply, a verdict
	// other than pass or fail), unreadable lines, and cases the judge file has no record for.
	JudgeErrors int
	// Provenance of each convo report, nil for a report written before provenance.
	Provenance []*Provenance
	// Cases the reports' case files declare; 0 when a report predates provenance.
	Declared int
	// Reports convo itself marked INCONCLUSIVE.
	Inconclusive []string
}

// Case is one case as read from a convo file, in file order.
type Case struct {
	ID string
	Outcome
}

// Report is one convo output file.
type Report struct {
	Provenance *Provenance
	Outcome    string // PASS | FAIL | INCONCLUSIVE; empty before provenance
	Cases      []Case
}

// legacyTransport matches the failure an older convo wrote for a turn without an answer:
// `turn 2 "prompt": HTTP 0 <error>`.
var legacyTransport = regexp.MustCompile(`(?s)^turn \d+ ".*": HTTP \d+ `)

// ReadReport reads one convo output file.
func ReadReport(path string) (Report, error) {
	data, err := os.ReadFile(path)
	if err != nil {
		return Report{}, err
	}
	raw, prov, outcome, err := DecodeCases[convoCase](data)
	if err != nil {
		return Report{}, fmt.Errorf("%s: %w", path, err)
	}
	rep := Report{Provenance: prov, Outcome: outcome, Cases: make([]Case, 0, len(raw))}
	for _, c := range raw {
		o := Outcome{DetOK: c.OK, Fails: c.Fails, Transport: c.TransportError, VoicingsChecked: c.VoicingsChecked, VoicingsUnverified: len(c.VoicingsUnverified)}
		if o.Transport == "" {
			for _, f := range c.Fails {
				if legacyTransport.MatchString(f) {
					o.Transport = f
					break
				}
			}
		}
		for _, t := range c.Turns {
			o.Agents = append(o.Agents, t.Agent)
			if t.Elapsed > o.Seconds {
				o.Seconds = t.Elapsed
			}
		}
		rep.Cases = append(rep.Cases, Case{ID: c.ID, Outcome: o})
	}
	return rep, nil
}

// ReadConvo reads the cases of one convo output file.
func ReadConvo(path string) ([]Case, error) {
	rep, err := ReadReport(path)
	return rep.Cases, err
}

// Load reads convo files and, when judgeFile is not empty, the judge verdicts of the same run.
// A case id that appears twice, in one file or across files, is an error: the later case
// would hide the earlier one.
func Load(convoFiles []string, judgeFile string) (Run, error) {
	r := Run{Cases: map[string]Outcome{}}
	declared, allProv := 0, true
	for _, path := range convoFiles {
		path = strings.TrimSpace(path)
		rep, err := ReadReport(path)
		if err != nil {
			return r, err
		}
		r.Provenance = append(r.Provenance, rep.Provenance)
		if rep.Provenance == nil {
			allProv = false
		} else {
			declared += rep.Provenance.CasesDeclared
		}
		if rep.Outcome == Inconclusive.String() {
			r.Inconclusive = append(r.Inconclusive, path)
		}
		for _, c := range rep.Cases {
			if _, dup := r.Cases[c.ID]; dup {
				return r, fmt.Errorf("%s: case id %q appears twice", path, c.ID)
			}
			r.Cases[c.ID] = c.Outcome
		}
	}
	if allProv {
		r.Declared = declared
	}
	if judgeFile == "" {
		return r, nil
	}
	return r, r.AddJudge(judgeFile)
}

// AddJudge merges the verdicts of a judge JSONL file into the run. Verdicts are read
// case-insensitively; anything but pass or fail is a judge error, as is an unreadable line and a
// case of the run with no record. Records for cases the run does not hold are ignored, except
// for their cost.
func (r *Run) AddJudge(judgeFile string) error {
	f, err := os.Open(judgeFile)
	if err != nil {
		return err
	}
	defer f.Close()
	seen := map[string]bool{}
	sc := bufio.NewScanner(f)
	sc.Buffer(make([]byte, 1<<20), 8<<20)
	for sc.Scan() {
		line := bytes.TrimSpace(sc.Bytes())
		if len(line) == 0 {
			continue
		}
		var j judgeRecord
		if json.Unmarshal(line, &j) != nil {
			r.JudgeErrors++
			continue
		}
		r.Cost += j.CostUSD
		o, ok := r.Cases[j.Case]
		if !ok {
			continue
		}
		seen[j.Case] = true
		v := ""
		if j.Verdict != nil {
			v = strings.ToLower(strings.TrimSpace(j.Verdict.Verdict))
		}
		if v != "pass" && v != "fail" {
			o.JudgeErr = true
			r.JudgeErrors++
			r.Cases[j.Case] = o
			continue
		}
		o.Judge, o.Reason = v, j.Verdict.Reason
		r.Cases[j.Case] = o
	}
	if err := sc.Err(); err != nil {
		return err
	}
	for id, o := range r.Cases {
		if !seen[id] {
			o.JudgeErr = true
			r.JudgeErrors++
			r.Cases[id] = o
		}
	}
	return nil
}

// TransportFailures lists, sorted, the cases convo could not get an answer for.
func (r Run) TransportFailures() []string {
	var ids []string
	for id, o := range r.Cases {
		if o.Transport != "" {
			ids = append(ids, id)
		}
	}
	sort.Strings(ids)
	return ids
}

// Problems lists why the run is not a measurement: no case, fewer cases than its case files
// declare, a report convo marked inconclusive, transport failures, or more judge errors than
// maxJudgeErrors (a negative maxJudgeErrors skips that check). Empty when the run can be trusted.
func (r Run) Problems(maxJudgeErrors int) []string {
	var p []string
	if len(r.Cases) == 0 {
		p = append(p, "it holds no case")
	}
	if r.Declared > 0 && len(r.Cases) < r.Declared {
		p = append(p, fmt.Sprintf("it holds %d case(s) but its case files declare %d", len(r.Cases), r.Declared))
	}
	for _, path := range r.Inconclusive {
		p = append(p, "convo marked "+path+" INCONCLUSIVE")
	}
	if ids := r.TransportFailures(); len(ids) > 0 {
		p = append(p, fmt.Sprintf("%d case(s) had a transport failure (%s)", len(ids), strings.Join(ids, ", ")))
	}
	if maxJudgeErrors >= 0 && r.JudgeErrors > maxJudgeErrors {
		p = append(p, fmt.Sprintf("%d judge error(s), more than the %d allowed", r.JudgeErrors, maxJudgeErrors))
	}
	return p
}

// CaseIDs reads the case ids declared by convo case files (YAML), in file order.
func CaseIDs(paths []string) ([]string, error) {
	var ids []string
	for _, path := range paths {
		raw, err := os.ReadFile(strings.TrimSpace(path))
		if err != nil {
			return nil, err
		}
		var cases []struct {
			ID string `yaml:"id"`
		}
		if err := yaml.Unmarshal(raw, &cases); err != nil {
			return nil, fmt.Errorf("%s: %w", path, err)
		}
		for _, c := range cases {
			ids = append(ids, c.ID)
		}
	}
	return ids, nil
}
