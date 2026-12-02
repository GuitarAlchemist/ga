package main

import (
	"strings"
	"testing"

	"gopkg.in/yaml.v3"
)

func TestReadStream_RoutingThenMultiLineTextThenDone(t *testing.T) {
	body := "data: {\"type\":\"routing\",\"agentId\":\"theory\",\"confidence\":0.9,\"routingMethod\":\"semantic\",\"trace\":{\"steps\":[]}}\n\n" +
		"data: | a | b |\ndata: |---|---|\n\n" +
		"data: done \n\n" +
		"data: [DONE]\n\n"

	r, err := readStream(strings.NewReader(body))
	if err != nil {
		t.Fatal(err)
	}
	if r.AgentID != "theory" || r.RoutingMethod != "semantic" || r.Confidence != 0.9 {
		t.Fatalf("routing = %q %q %v", r.AgentID, r.RoutingMethod, r.Confidence)
	}
	if want := "| a | b |\n|---|---|done "; r.Answer != want {
		t.Fatalf("answer = %q, want %q", r.Answer, want)
	}
	if string(r.Trace) != `{"steps":[]}` {
		t.Fatalf("trace = %s", r.Trace)
	}
}

func TestReadStream_ErrorEventFails(t *testing.T) {
	body := "event: error\ndata: {\"error\":\"Service is busy.\"}\n\n"

	if _, err := readStream(strings.NewReader(body)); err == nil || !strings.Contains(err.Error(), "busy") {
		t.Fatalf("err = %v, want the stream error", err)
	}
}

func TestReadStream_TruncatedStreamFails(t *testing.T) {
	body := "data: {\"type\":\"routing\",\"agentId\":\"theory\"}\n\ndata: partial\n\n"

	if _, err := readStream(strings.NewReader(body)); err == nil {
		t.Fatal("a stream without [DONE] must fail")
	}
}

func TestReadStream_TextJsonShapedLikeRoutingAfterRoutingIsText(t *testing.T) {
	body := "data: {\"type\":\"routing\",\"agentId\":\"theory\"}\n\n" +
		"data: {\"type\":\"routing\",\"agentId\":\"x\"}\n\n" +
		"data: [DONE]\n\n"

	r, err := readStream(strings.NewReader(body))
	if err != nil {
		t.Fatal(err)
	}
	if r.AgentID != "theory" || r.Answer != `{"type":"routing","agentId":"x"}` {
		t.Fatalf("agent %q answer %q", r.AgentID, r.Answer)
	}
}

func TestPlan_StepsCheckEveryTurn_TurnsCheckTheLast(t *testing.T) {
	var cases []testCase
	src := "- id: s\n  kind: session\n  steps:\n    - say: one\n      all: [A]\n    - say: two\n      agent: [skill.capo]\n- id: t\n  kind: free\n  turns: [x, y]\n  all: [B]\n"
	if err := yaml.Unmarshal([]byte(src), &cases); err != nil {
		t.Fatal(err)
	}
	prompts, cs := cases[0].plan()
	if len(prompts) != 2 || cs[0] == nil || cs[0].All[0] != "A" || cs[1].Agent[0] != "skill.capo" {
		t.Fatalf("steps plan = %v %+v", prompts, cs)
	}
	prompts, cs = cases[1].plan()
	if len(prompts) != 2 || cs[0] != nil || cs[1] == nil || cs[1].All[0] != "B" {
		t.Fatalf("turns plan = %v %+v", prompts, cs)
	}
}

func TestOracle_FailsAWrongDiagramAndCountsTheRight(t *testing.T) {
	fails, checked, unverified := oracle("- **Am** `x-0-2-2-1-0`\n- **G7** `3-2-0-0-0-1`\n- **Cmaj7#11b13** `x-3-2-0-0-0`")
	if checked != 2 || len(unverified) != 1 {
		t.Fatalf("checked=%d unverified=%v", checked, unverified)
	}
	if len(fails) != 0 {
		t.Fatalf("fails=%v", fails)
	}
	fails, _, _ = oracle("- **Am** `x-0-2-2-2-0`")
	if len(fails) != 1 || !strings.Contains(fails[0], "foreign note C#") {
		t.Fatalf("fails=%v", fails)
	}
}
