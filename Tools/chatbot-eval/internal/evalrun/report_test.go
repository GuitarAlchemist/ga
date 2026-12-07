package evalrun

import "testing"

func TestReadConvo_LegacyTransportFailureIsRecognized(t *testing.T) {
	dir := t.TempDir()
	p := write(t, dir, "c.json", `[{"id":"c","ok":false,"fails":["turn 2 \"and in G?\": HTTP 503 <nil>"]},`+
		`{"id":"d","ok":false,"fails":["turn 1: missing \"HTTP 0\""]}]`)

	cases, err := ReadConvo(p)
	if err != nil {
		t.Fatal(err)
	}
	if cases[0].Transport == "" {
		t.Error("an HTTP failure written by an older convo is a transport failure")
	}
	if cases[1].Transport != "" {
		t.Errorf("a failed check is not a transport failure: %q", cases[1].Transport)
	}
}

func TestReadConvo_ReportWithProvenance(t *testing.T) {
	dir := t.TempDir()
	p := write(t, dir, "c.json", `{"provenance":{"hostUrl":"http://h","caseFileSha256":"ab","casesDeclared":1},"outcome":"INCONCLUSIVE",`+
		`"cases":[{"id":"c","ok":false,"transportError":"HTTP 500","fails":["turn 1: HTTP 500"]}]}`)

	rep, err := ReadReport(p)
	if err != nil {
		t.Fatal(err)
	}
	if rep.Provenance == nil || rep.Provenance.HostURL != "http://h" || rep.Provenance.CasesDeclared != 1 {
		t.Fatalf("provenance = %+v", rep.Provenance)
	}
	if len(rep.Cases) != 1 || rep.Cases[0].Transport != "HTTP 500" {
		t.Fatalf("cases = %+v", rep.Cases)
	}
}
