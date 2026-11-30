package main

import (
	"strings"
	"testing"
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
