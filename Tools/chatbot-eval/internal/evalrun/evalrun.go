// Package evalrun reads the outputs of one chatbot evaluation run: the JSON written by convo
// and, optionally, the JSONL written by judge. evalgate and abrun share it so they agree on
// what a good case is.
package evalrun

import (
	"bufio"
	"encoding/json"
	"fmt"
	"os"
	"strings"
)

type convoCase struct {
	ID    string   `json:"id"`
	OK    bool     `json:"ok"`
	Fails []string `json:"fails"`
	Turns []struct {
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
	DetOK   bool
	Fails   []string // deterministic check failures reported by convo
	Judge   string   // pass | fail | "" (no verdict)
	Reason  string
	Seconds float64  // slowest turn
	Agents  []string // answering agent of each turn, in order
	// Chord diagrams the theory oracle checked, and the number it could not read.
	VoicingsChecked    int
	VoicingsUnverified int
}

// Good reports whether the deterministic checks passed and the judge did not fail the case.
// A judge error is no verdict, not a failure.
func (o Outcome) Good() bool { return o.DetOK && o.Judge != "fail" }

// Run is every case of one run, keyed by case id.
type Run struct {
	Cases map[string]Outcome
	Cost  float64
	// Judge records without a verdict (API error or unreadable reply).
	JudgeErrors int
}

// Case is one case as read from a convo file, in file order.
type Case struct {
	ID string
	Outcome
}

// ReadConvo reads one convo output file.
func ReadConvo(path string) ([]Case, error) {
	data, err := os.ReadFile(path)
	if err != nil {
		return nil, err
	}
	var raw []convoCase
	if err := json.Unmarshal(data, &raw); err != nil {
		return nil, fmt.Errorf("%s: %w", path, err)
	}
	cases := make([]Case, 0, len(raw))
	for _, c := range raw {
		o := Outcome{DetOK: c.OK, Fails: c.Fails, VoicingsChecked: c.VoicingsChecked, VoicingsUnverified: len(c.VoicingsUnverified)}
		for _, t := range c.Turns {
			o.Agents = append(o.Agents, t.Agent)
			if t.Elapsed > o.Seconds {
				o.Seconds = t.Elapsed
			}
		}
		cases = append(cases, Case{ID: c.ID, Outcome: o})
	}
	return cases, nil
}

// Load reads convo files and, when judgeFile is not empty, the judge verdicts of the same run.
func Load(convoFiles []string, judgeFile string) (Run, error) {
	r := Run{Cases: map[string]Outcome{}}
	for _, path := range convoFiles {
		cases, err := ReadConvo(strings.TrimSpace(path))
		if err != nil {
			return r, err
		}
		for _, c := range cases {
			r.Cases[c.ID] = c.Outcome
		}
	}
	if judgeFile == "" {
		return r, nil
	}
	return r, r.AddJudge(judgeFile)
}

// AddJudge merges the verdicts of a judge JSONL file into the run. Records for cases the run
// does not hold are ignored, except for their cost.
func (r *Run) AddJudge(judgeFile string) error {
	f, err := os.Open(judgeFile)
	if err != nil {
		return err
	}
	defer f.Close()
	sc := bufio.NewScanner(f)
	sc.Buffer(make([]byte, 1<<20), 8<<20)
	for sc.Scan() {
		var j judgeRecord
		if json.Unmarshal(sc.Bytes(), &j) != nil {
			continue
		}
		r.Cost += j.CostUSD
		o, ok := r.Cases[j.Case]
		if !ok {
			continue
		}
		if j.Verdict == nil {
			r.JudgeErrors++
			continue
		}
		o.Judge, o.Reason = j.Verdict.Verdict, j.Verdict.Reason
		r.Cases[j.Case] = o
	}
	return sc.Err()
}
