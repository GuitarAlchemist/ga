package theory

import (
	"strings"
	"testing"
)

// Diagrams the production chatbot returned on 2026-12-01, checked by hand.
func TestCheckVoicing_CorrectShapesPass(t *testing.T) {
	cases := []struct{ chord, diagram string }{
		{"Cmaj7", "x-3-2-0-0-0"},
		{"Cmaj7", "x-3-x-0-0-0"},
		{"E7#9", "0-2-0-1-3-3"},
		{"Dm7", "x-5-x-2-1-1"},
		{"Dm7/C", "x-3-x-2-3-1"},
		{"G", "3-2-0-0-0-3"},
		{"G", "320003"},
		{"C", "x32010"},
		{"Am", "x02210"},
		{"Bm7b5", "x-2-3-2-3-x"},
		{"F#°7", "2-x-1-2-1-x"},
		{"A5", "5-7-7-x-x-x"},
		{"Bb", "x-1-3-3-3-1"},
	}
	for _, c := range cases {
		if problems, verified := CheckVoicing(c.chord, c.diagram); !verified || len(problems) > 0 {
			t.Errorf("%s %s: verified=%v problems=%v", c.chord, c.diagram, verified, problems)
		}
	}
}

func TestCheckVoicing_WrongShapesFail(t *testing.T) {
	cases := []struct{ chord, diagram, want string }{
		{"Cmaj7", "x-3-2-0-1-0", "missing"}, // C major (C E G C E), not Cmaj7: no B
		{"Am", "x-0-2-2-2-0", "foreign"},    // A major: C# is not in Am
		{"G7", "3-2-0-0-0-3", "missing"},    // no F
		{"C/E", "x-3-2-0-1-0", "bass"},      // lowest note is C
		{"D", "x-x-0-9-3-2", "span"},        // frets 2..9
		{"G", "x-x-x-x-x-3", "strings"},     // one string
		{"A/E", "12-0-11-9-10-9", "bass"},   // the open A sounds below the fretted low E
		{"C/E", "x-x-x-x-x-x", "strings"},   // nothing sounds: reported, not a panic
	}
	for _, c := range cases {
		problems, verified := CheckVoicing(c.chord, c.diagram)
		if !verified {
			t.Errorf("%s %s: not verified", c.chord, c.diagram)
			continue
		}
		if !strings.Contains(strings.Join(problems, "; "), c.want) {
			t.Errorf("%s %s: problems=%v, want one mentioning %q", c.chord, c.diagram, problems, c.want)
		}
	}
}

func TestCheckVoicing_UnknownChordIsUnverified(t *testing.T) {
	if _, verified := CheckVoicing("Cmaj7#11b13alt", "x-3-2-0-0-0"); verified {
		t.Fatal("an unknown chord quality must be reported unverified, not judged")
	}
	if _, verified := CheckVoicing("C", "not-a-diagram"); verified {
		t.Fatal("an unreadable diagram must be reported unverified")
	}
}

func TestExtractVoicings_ReadsChordAndDiagramPairs(t *testing.T) {
	answer := "Found 2 voicings:\n- **Cmaj7** `x-3-2-0-0-0` (guitar, score 0.600)\n- **Dm7/C** `x-3-x-2-3-1`\nAlso try **G** (`320003`)."
	answer += "\n1. **C major** — `x-3-2-0-1-0` — first position.\nOpen D major is shaped `x-x-0-2-3-2`. Don't play `x-x-x-x-x-x`.\n**A minor**: `x-0-2-2-1-0`\n- **Cmaj7#11b13alt** `x-3-2-0-0-0`"
	got := ExtractVoicings(answer)
	want := []Voicing{{"Cmaj7", "x-3-2-0-0-0"}, {"Dm7/C", "x-3-x-2-3-1"}, {"G", "320003"}, {"C", "x-3-2-0-1-0"}, {"D", "x-x-0-2-3-2"}, {"Am", "x-0-2-2-1-0"}, {"Cmaj7#11b13alt", "x-3-2-0-0-0"}}
	if len(got) != len(want) {
		t.Fatalf("got %v, want %v", got, want)
	}
	for i := range want {
		if got[i] != want[i] {
			t.Errorf("got[%d] = %v, want %v", i, got[i], want[i])
		}
	}
}

func TestChordTones_Spelling(t *testing.T) {
	cases := map[string][]int{
		"C":      {0, 4, 7},
		"Ebm7":   {3, 6, 10, 1},
		"F#7":    {6, 10, 1, 4},
		"Bbmaj7": {10, 2, 5, 9},
	}
	for sym, want := range cases {
		c, ok := ParseChord(sym)
		if !ok {
			t.Errorf("%s: not parsed", sym)
			continue
		}
		for _, pc := range want {
			if !c.Allowed[pc] {
				t.Errorf("%s: pitch class %d missing from %v", sym, pc, c.Allowed)
			}
		}
	}
}
